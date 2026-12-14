using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using System.Xml.Linq;

namespace CodexLink
{
    internal sealed class RecoveryTarget
    {
        internal readonly string Key;
        internal readonly IPAddress Exit;
        internal readonly int Port;
        internal readonly string Server;
        internal readonly ClashProfile Profile;

        internal RecoveryTarget(string key,IPAddress exit,int port,string server,ClashProfile profile)
        { Key=key; Exit=exit; Port=port; Server=server; Profile=profile; }

        internal static RecoveryTarget From(Settings settings)
        {
            string identity; IPAddress exit; int port;
            if(!NodeSync.TryBoundIdentity(settings,out exit,out port,out identity)) return null;
            try
            {
                var profile=ClashProfiles.Find(ClashProfiles.ProfileDirectory,settings.ClashProfileFile);
                if(profile==null || !profile.IsVip16888) return null;
                var fields=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(settings.NodeJson);
                if((string)fields["type"]!="vless") return null;
                string server=(string)fields["server"];
                using(var sha=SHA256.Create())
                {
                    var key=Encoding.UTF8.GetBytes(profile.FileName+"\n"+identity);
                    return new RecoveryTarget(BitConverter.ToString(sha.ComputeHash(key)).Replace("-",""),exit,port,server,profile);
                }
            }
            catch(IOException) {return null;}
            catch(InvalidDataException) {return null;}
            catch(UnauthorizedAccessException) {return null;}
            catch(ArgumentException) {return null;}
        }

        // Bad credentials, DNS failure and a single website failure do not
        // establish that replacing this assigned TCP listener would help.
        internal async Task<bool> EntryRefusesOrTimesOut(CancellationToken token)
        {
            return await EntryRefusesOrTimesOut(Server,Port,token).ConfigureAwait(false);
        }

        internal static Task<bool> CandidateRefusesOrTimesOut(ImportedNode candidate,CancellationToken token)
        {
            var node=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(candidate.Json);
            return EntryRefusesOrTimesOut((string)node["server"],(int)node["port"],token);
        }

        static async Task<bool> EntryRefusesOrTimesOut(string server,int port,CancellationToken token)
        {
            IPAddress literal;
            IPAddress[] addresses;
            if(IPAddress.TryParse(server,out literal)) addresses=new[]{literal};
            else
            {
                var resolve=Dns.GetHostAddressesAsync(server);
                if(await Task.WhenAny(resolve,Task.Delay(4000,token)).ConfigureAwait(false)!=resolve)
                {token.ThrowIfCancellationRequested();return false;}
                try {addresses=await resolve.ConfigureAwait(false);}
                catch(SocketException) {return false;}
            }
            if(addresses.Length==0) return false;
            using(var socket=new TcpClient())
            using(var stop=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(stop.Token.Register(socket.Close))
            {
                stop.CancelAfter(TimeSpan.FromSeconds(5));
                try { await socket.ConnectAsync(addresses,port).ConfigureAwait(false); return false; }
                catch(SocketException error)
                {
                    token.ThrowIfCancellationRequested();
                    return stop.IsCancellationRequested || error.SocketErrorCode==SocketError.ConnectionRefused ||
                        error.SocketErrorCode==SocketError.TimedOut;
                }
                catch(ObjectDisposedException)
                {
                    token.ThrowIfCancellationRequested();
                    return stop.IsCancellationRequested;
                }
            }
        }
    }

    internal enum RotationPhase { Watching, Reconcile, CoolingDown, Waiting, Refresh, Expired }

    internal sealed class PortRecovery
    {
        readonly string path;
        readonly Func<DateTime> now;
        Record record;

        sealed class Record
        {
            internal string Key="";
            internal bool Enabled;
            internal int OldPort;
            internal DateTime VoteUtc, SubmittedUtc, ReadyUtc, FirstRefreshUtc, CooldownUtc;
            internal Record Copy() {return (Record)MemberwiseClone();}
        }

        internal PortRecovery(string root,Func<DateTime> clock=null)
        {
            path=Path.Combine(root,"port-recovery.xml");
            now=clock??(()=>DateTime.UtcNow);
            record=Read();
        }

        internal bool Enabled(string key) {return record.Key==key && record.Enabled;}
        internal bool HasSubmission(string key) {return record.Key==key && record.OldPort!=0;}
        internal int OldPort {get{return record.OldPort;}}

        internal void SetEnabled(string key,bool value)
        {
            // An unfinished replacement belongs to its originally authorized line.
            if(record.Key!=key && !CanChangeTarget())
                throw new InvalidOperationException("前一次换端口仍在等待或冷却，暂不能改绑。");
            var next=record.Key==key?record.Copy():new Record {Key=key};
            next.Enabled=value;
            Write(next);
        }

        bool CanChangeTarget()
        {
            return record.OldPort==0 && now()>=record.CooldownUtc;
        }

        internal RotationPhase Phase(string key)
        {
            if(record.Key!=key) return RotationPhase.Watching;
            if(record.OldPort!=0)
            {
                if(record.ReadyUtc==DateTime.MinValue) return RotationPhase.Reconcile;
                if(now()<record.ReadyUtc) return RotationPhase.Waiting;
                return record.FirstRefreshUtc==DateTime.MinValue || now()<record.FirstRefreshUtc.AddMinutes(20)
                    ?RotationPhase.Refresh:RotationPhase.Expired;
            }
            if(now()<record.CooldownUtc) return RotationPhase.CoolingDown;
            return RotationPhase.Watching;
        }

        internal bool ObserveFailure(string key)
        {
            if(!Enabled(key) || Phase(key)!=RotationPhase.Watching) return false;
            DateTime time=now();
            if(record.VoteUtc==DateTime.MinValue || record.VoteUtc>time || time-record.VoteUtc>TimeSpan.FromMinutes(6))
            {
                var next=record.Copy();
                next.VoteUtc=time;
                Write(next);
                return false;
            }
            return time-record.VoteUtc>=TimeSpan.FromSeconds(45);
        }

        internal void ClearObservation(string key)
        {
            if(record.Key!=key || record.VoteUtc==DateTime.MinValue) return;
            var next=record.Copy();
            next.VoteUtc=DateTime.MinValue;
            Write(next);
        }

        internal bool CanSubmit(string key,bool manual)
        {
            return (manual || Enabled(key)) && Phase(key)==RotationPhase.Watching &&
                (record.Key==key || CanChangeTarget());
        }

        internal void BeginSubmission(string key,int oldPort,bool manual=false)
        {
            if(!CanSubmit(key,manual) || oldPort<1 || oldPort>65535)
                throw new InvalidOperationException("当前线路尚不能提交端口更换。");
            var next=record.Key==key?record.Copy():new Record {Key=key};
            next.VoteUtc=DateTime.MinValue;
            next.OldPort=oldPort;
            next.SubmittedUtc=now();
            next.CooldownUtc=next.SubmittedUtc.AddHours(3);
            next.ReadyUtc=DateTime.MinValue;
            next.FirstRefreshUtc=DateTime.MinValue;
            Write(next);
        }

        internal void Confirm(string key,int minutes)
        {
            if(record.Key!=key || Phase(key)!=RotationPhase.Reconcile || minutes<1 || minutes>60)
                throw new InvalidOperationException("无法确认本轮端口更换。");
            var next=record.Copy();
            DateTime receipt=now();
            next.ReadyUtc=receipt.AddMinutes(minutes);
            next.CooldownUtc=receipt.AddHours(3);
            Write(next);
        }

        internal void Complete(string key)
        {
            if(record.Key!=key || record.OldPort==0) return;
            var next=record.Copy();
            next.OldPort=0;
            next.ReadyUtc=DateTime.MinValue;
            next.FirstRefreshUtc=DateTime.MinValue;
            Write(next);
        }

        internal void BeforeSendRejected(string key,bool cooldown)
        {
            if(record.Key!=key || Phase(key)!=RotationPhase.Reconcile) return;
            if(cooldown) {Complete(key); return;}
            var next=record.Copy();
            next.OldPort=0;
            next.SubmittedUtc=next.CooldownUtc=DateTime.MinValue;
            Write(next);
        }

        internal void MarkFirstRefresh(string key)
        {
            if(record.Key!=key || Phase(key)!=RotationPhase.Refresh || record.FirstRefreshUtc!=DateTime.MinValue) return;
            var next=record.Copy();
            next.FirstRefreshUtc=now();
            Write(next);
        }

        internal string Countdown(string key)
        {
            if(Phase(key)!=RotationPhase.Waiting) return "";
            var remaining=TimeSpan.FromSeconds(Math.Ceiling((record.ReadyUtc-now()).TotalSeconds));
            return ((int)remaining.TotalMinutes).ToString("00",CultureInfo.InvariantCulture)+":"+
                remaining.Seconds.ToString("00",CultureInfo.InvariantCulture);
        }

        Record Read()
        {
            if(!File.Exists(path)) return new Record();
            var info=new FileInfo(path);
            if(info.Length>4096) throw new InvalidDataException("自动换端口记录无法读取。");
            var data=XDocument.Load(path).Root;
            if(data==null || data.Name!="portRecovery") throw new InvalidDataException("自动换端口记录无法读取。");
            var parsed=new Record {
                Key=(string)data.Attribute("binding")??"", Enabled=(bool?)data.Attribute("enabled")??false,
                OldPort=(int?)data.Attribute("oldPort")??0,
                VoteUtc=Time(data,"firstFailure"), SubmittedUtc=Time(data,"submitted"), ReadyUtc=Time(data,"refresh"),
                FirstRefreshUtc=Time(data,"firstRefresh"), CooldownUtc=Time(data,"cooldown")
            };
            if(parsed.Key.Length!=64 || parsed.OldPort<0 || parsed.OldPort>65535 ||
                (parsed.OldPort!=0 && parsed.SubmittedUtc==DateTime.MinValue) ||
                (parsed.ReadyUtc!=DateTime.MinValue && (parsed.OldPort==0 || parsed.ReadyUtc<=parsed.SubmittedUtc)) ||
                (parsed.FirstRefreshUtc!=DateTime.MinValue && (parsed.ReadyUtc==DateTime.MinValue || parsed.FirstRefreshUtc<parsed.ReadyUtc)))
                throw new InvalidDataException("自动换端口记录无法读取。");
            return parsed;
        }

        static DateTime Time(XElement root,string name)
        {
            return new DateTime((long?)root.Attribute(name)??0,DateTimeKind.Utc);
        }

        void Write(Record next)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                new XElement("portRecovery",new XAttribute("binding",next.Key),new XAttribute("enabled",next.Enabled),
                    new XAttribute("oldPort",next.OldPort),new XAttribute("firstFailure",next.VoteUtc.Ticks),
                    new XAttribute("submitted",next.SubmittedUtc.Ticks),new XAttribute("refresh",next.ReadyUtc.Ticks),
                    new XAttribute("firstRefresh",next.FirstRefreshUtc.Ticks),new XAttribute("cooldown",next.CooldownUtc.Ticks)).Save(temp);
                if(File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
                record=next;
            }
            finally {if(File.Exists(temp)) File.Delete(temp);}
        }
    }
}
