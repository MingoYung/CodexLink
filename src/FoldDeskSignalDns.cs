using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal static class FoldDeskSignalDns
    {
        internal const string Host="0.peerjs.com";
        const int MaxBody=32768;
        [DataContract] internal sealed class Reply
        {
            [DataMember(IsRequired=true)] public int Status {get;set;}
            [DataMember(IsRequired=true)] public bool TC {get;set;}
            [DataMember(IsRequired=true)] public Question[] Question {get;set;}
            [DataMember] public Record[] Answer {get;set;}
        }
        [DataContract] internal class Question
        {
            [DataMember(IsRequired=true)] public string name {get;set;}
            [DataMember(IsRequired=true)] public int type {get;set;}
        }
        [DataContract] internal sealed class Record : Question
        {
            [DataMember(IsRequired=true)] public int TTL {get;set;}
            [DataMember(IsRequired=true)] public string data {get;set;}
        }
        internal static bool Public(IPAddress ip)
        {
            if(ip==null)return false;
            byte[] a=ip.GetAddressBytes();
            if(a.Length==4)
                return !(a[0]==0 || a[0]==10 || a[0]==127 || a[0]>=224 || (a[0]==100 && (a[1]&192)==64) ||
                    (a[0]==169 && a[1]==254) || (a[0]==172 && (a[1]&240)==16) ||
                    (a[0]==192 && (a[1]==168 || (a[1]==0 && (a[2]==0 || a[2]==2)) ||
                        (a[1]==88 && a[2]==99) || (a[1]==31 && a[2]==196) || (a[1]==52 && a[2]==193) ||
                        (a[1]==175 && a[2]==48))) || (a[0]==198 && ((a[1]&254)==18 || (a[1]==51 && a[2]==100))) ||
                    (a[0]==203 && a[1]==0 && a[2]==113));
            return a.Length==16 && ip.ScopeId==0 && (a[0]&224)==32 && !(a[0]==32 &&
                ((a[1]==1 && (a[2]<2 || (a[2]==13 && a[3]==184))) || a[1]==2)) &&
                !(a[0]==63 && (a[1]==254 || (a[1]==255 && (a[2]&240)==0)));
        }
        static string Name(string value)
        {
            if(String.IsNullOrEmpty(value) || value.Length>254)throw new InvalidDataException();
            string name=value.EndsWith(".",StringComparison.Ordinal)?value.Substring(0,value.Length-1):value;
            if(name.Length==0 || name.Length>253 || name.Split('.').Any(label=>label.Length==0 || label.Length>63 ||
                label[0]=='-' || label[label.Length-1]=='-' || label.Any(c=>!(c>='a' && c<='z' || c>='A' && c<='Z' || c>='0' && c<='9' || c=='-'))))
                throw new InvalidDataException();
            return name.ToLowerInvariant();
        }
        internal static int Lifetime(Stream body,IPAddress target,int age)
        {
            if(!Public(target) || age<0)return 0;
            var reply=(Reply)new DataContractJsonSerializer(typeof(Reply)).ReadObject(body);
            int type=target.AddressFamily==AddressFamily.InterNetwork?1:28;
            if(reply.Status!=0 || reply.TC || reply.Question==null || reply.Question.Length!=1 ||
                Name(reply.Question[0].name)!=Host || reply.Question[0].type!=type ||
                reply.Answer==null || reply.Answer.Length>48)return 0;
            string owner=Host;
            int ttl=Int32.MaxValue;
            var visited=new System.Collections.Generic.HashSet<string>();
            for(int hop=0;hop<9 && visited.Add(owner);hop++)
            {
                var rows=reply.Answer.Where(r=>Name(r.name)==owner).ToArray();
                var alias=rows.Where(r=>r.type==5).ToArray();
                var addresses=rows.Where(r=>r.type==type).ToArray();
                if(alias.Length>0)
                {
                    if(alias.Length!=1 || rows.Any(r=>r.type==1 || r.type==28) || alias[0].TTL<=age)return 0;
                    owner=Name(alias[0].data);ttl=Math.Min(ttl,alias[0].TTL);continue;
                }
                bool found=false;
                foreach(var row in addresses)
                {
                    IPAddress parsed;
                    if(row.TTL<=age || !IPAddress.TryParse(row.data,out parsed) || parsed.AddressFamily!=target.AddressFamily ||
                        !Public(parsed) || row.data.IndexOf('%')>=0)return 0;
                    ttl=Math.Min(ttl,row.TTL);found|=parsed.Equals(target);
                }
                return found && ttl>age?Math.Min(60,ttl-age):0;
            }
            return 0;
        }
        internal static async Task<int> Resolve(IPAddress target,CancellationToken stop)
        {
            if(!Public(target))return 0;
            string type=target.AddressFamily==AddressFamily.InterNetwork?"A":"AAAA";
            // The resolver uses the existing protected route. No physical rule is ever granted to this helper.
            var request=(HttpWebRequest)WebRequest.Create("https://dns.google/resolve?name=0.peerjs.com&type="+type+"&edns_client_subnet=0.0.0.0%2F0");
            request.AllowAutoRedirect=false;request.UseDefaultCredentials=false;request.CookieContainer=null;
            request.Accept="application/json";request.Headers[HttpRequestHeader.CacheControl]="no-cache";
            request.AutomaticDecompression=DecompressionMethods.None;request.KeepAlive=false;
            var watch=Stopwatch.StartNew();
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(4500);
                using(timeout.Token.Register(request.Abort))
                using(var response=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                using(var input=response.GetResponseStream())
                using(var body=new MemoryStream())
                {
                    int age=0;
                    string header=response.Headers["Age"];
                    if(response.StatusCode!=HttpStatusCode.OK || response.ContentLength>MaxBody ||
                        (header!=null && (!Int32.TryParse(header,NumberStyles.None,CultureInfo.InvariantCulture,out age) || age<0)))return 0;
                    byte[] data=new byte[2048];int count;
                    while((count=await input.ReadAsync(data,0,data.Length,timeout.Token).ConfigureAwait(false))>0)
                    {
                        if(body.Length+count>MaxBody)return 0;
                        body.Write(data,0,count);
                    }
                    body.Position=0;
                    return Math.Max(0,Lifetime(body,target,age)-(int)Math.Ceiling(watch.Elapsed.TotalSeconds));
                }
            }
        }
    }
}
