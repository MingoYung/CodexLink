using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    internal sealed class FoldDeskSignalBroker : IDisposable
    {
        readonly FoldDeskRoute route;
        readonly string consent;
        readonly Func<IPAddress,CancellationToken,Task<int>> resolve;
        NamedPipeServerStream pipe;
        readonly CancellationTokenSource stop=new CancellationTokenSource();
        readonly object gate=new object();
        FoldDeskSignalSocket activeSocket;
        TunFence activeFilter;
        Timer deadline;
        long expiresAt;
        bool closing;
        static string Name {get {using(var self=Process.GetCurrentProcess())return "CodexLink.FoldDesk.PeerJS.v1."+self.SessionId;}}

        internal static FoldDeskSignalBroker Start(FoldDeskRoute route,string consent)
        {
            if(!FoldDeskRoute.SignalCapable(route.VerifiedDigest) || consent!=FoldDeskMemory.Encode(route.Selected.Id,route.VerifiedDigest))
                return null;
            var owned=FoldDeskRoute.VerifyPinned(route.Selected.Id,route.VerifiedDigest);
            try{return new FoldDeskSignalBroker(owned,consent,FoldDeskSignalDns.Resolve);}
            catch{owned.Dispose();throw;}
        }
        FoldDeskSignalBroker(FoldDeskRoute verified,string saved,Func<IPAddress,CancellationToken,Task<int>> resolver)
        {
            route=verified;consent=saved;resolve=resolver;
            pipe=CreatePipe();
            var token=stop.Token;
            Task.Run(()=>Listen(token)).ContinueWith(t=>stop.Dispose(),TaskScheduler.Default);
        }
        static NamedPipeServerStream CreatePipe()
        {
            var acl=new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
            using(var user=WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(user.User,PipeAccessRights.FullControl,AccessControlType.Allow));
            return new NamedPipeServerStream(Name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,4096,acl);
        }
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle,out uint pid);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool QueryFullProcessImageName(IntPtr process,uint flags,StringBuilder name,ref int count);

        Process Client()
        {
            uint pid;
            if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid) || pid>Int32.MaxValue)throw new InvalidDataException();
            var client=Process.GetProcessById((int)pid);
            try
            {
                int size=32768;var name=new StringBuilder(size);
                using(var self=Process.GetCurrentProcess())
                    if(client.SessionId!=self.SessionId || !QueryFullProcessImageName(client.Handle,0,name,ref size) ||
                        !String.Equals(name.ToString(),FoldDeskRoute.ImagePath,StringComparison.OrdinalIgnoreCase) ||
                        route.ImageChangedUtc==DateTime.MinValue || client.StartTime.ToUniversalTime()<route.ImageChangedUtc)
                        throw new InvalidDataException();
                return client;
            }catch{client.Dispose();throw;}
        }
        bool Authorized(Process client)
        {
            return !client.HasExited && FoldDeskMemory.Read()==consent && route.AdapterStillSelected() && TunFence.GlobalBlocked();
        }
        static async Task<string> ReadLine(Stream input,CancellationToken token)
        {
            var bytes=new byte[2048];int length=0;
            while(length<bytes.Length)
            {
                int count=await input.ReadAsync(bytes,length,bytes.Length-length,token).ConfigureAwait(false);
                if(count==0)throw new EndOfStreamException();
                int end=Array.IndexOf(bytes,(byte)10,length,count);
                if(end>=0 && end!=length+count-1)throw new InvalidDataException();
                for(int i=length;i<(end<0?length+count:end);i++)if(bytes[i]<32 || bytes[i]>126)throw new InvalidDataException();
                if(end>=0)return Encoding.ASCII.GetString(bytes,0,end);
                length+=count;
            }
            throw new InvalidDataException();
        }
        static FoldDeskSignalSocket Request(string line,FoldDeskRoute.Adapter adapter)
        {
            string[] f=line.Split(' ');
            IPAddress target;int port;
            if(f.Length!=5 || f[0]!="FD1" || f[1]!="OPEN" || f[2].IndexOf('%')>=0 || !IPAddress.TryParse(f[2],out target) ||
                !String.Equals(target.ToString(),f[2],StringComparison.OrdinalIgnoreCase) || !FoldDeskSignalDns.Public(target) ||
                !Int32.TryParse(f[3],NumberStyles.None,CultureInfo.InvariantCulture,out port) || f[4].Length!=840)
                throw new InvalidDataException();
            return FoldDeskSignalSocket.Import(Convert.FromBase64String(f[4]),target,port,adapter);
        }
        Task Send(string line,CancellationToken token)
        {
            byte[] bytes=Encoding.ASCII.GetBytes(line+"\n");
            return pipe.WriteAsync(bytes,0,bytes.Length,token);
        }
        void Withdraw()
        {
            lock(gate)
            {
                if(activeSocket!=null){activeSocket.Disconnect();activeSocket=null;}
                if(activeFilter!=null){activeFilter.Dispose();activeFilter=null;}
                if(deadline!=null){deadline.Dispose();deadline=null;}
            }
        }
        void Arm(int seconds)
        {
            expiresAt=Stopwatch.GetTimestamp()+(long)seconds*Stopwatch.Frequency;
            if(deadline==null)deadline=new Timer(Expire,null,seconds*1000,Timeout.Infinite);
            else deadline.Change(seconds*1000,Timeout.Infinite);
        }
        void Expire(object unused)
        {
            lock(gate)
            {
                if(activeFilter==null)return;
                long ticks=expiresAt-Stopwatch.GetTimestamp();
                if(ticks<=0)Withdraw();
                else deadline.Change((int)Math.Ceiling(1000.0*ticks/Stopwatch.Frequency),Timeout.Infinite);
            }
        }
        async Task Serve(Process client,CancellationToken token,Action acknowledged)
        {
            using(var handshake=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(var abort=handshake.Token.Register(pipe.Dispose))
            {
                handshake.CancelAfter(6000);
                string message=await ReadLine(pipe,handshake.Token).ConfigureAwait(false);
                using(var socket=Request(message,route.Selected))
                {
                    int ttl=await resolve(socket.Remote,handshake.Token).ConfigureAwait(false);
                    if(ttl<=0 || !Authorized(client))throw new InvalidDataException();
                    var life=Stopwatch.StartNew();
                    lock(gate)
                    {
                        if(closing || handshake.IsCancellationRequested)throw new OperationCanceledException();
                        activeFilter=TunFence.OpenFoldDeskSignal(route.Selected,socket);activeSocket=socket;Arm(ttl);
                    }
                    try
                    {
                        await Send("FD1 OK",handshake.Token).ConfigureAwait(false);
                        handshake.CancelAfter(Timeout.Infinite);abort.Dispose();acknowledged();
                        byte[] end=new byte[1];
                        using(var session=CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            try
                            {
                                var endOfPipe=pipe.ReadAsync(end,0,1,session.Token);
                                Task<int> refresh=null;
                                while(!endOfPipe.IsCompleted && !session.IsCancellationRequested && Authorized(client))
                                {
                                    int remaining=(int)(ttl*1000-life.ElapsedMilliseconds);
                                    if(remaining<=0)break;
                                    if(refresh==null && life.ElapsedMilliseconds>=ttl*500)
                                    {
                                        refresh=resolve(socket.Remote,session.Token);
                                        ObserveFailure(refresh);
                                    }
                                    if(refresh!=null && refresh.IsCompleted)
                                    {
                                        int renewed=await refresh.ConfigureAwait(false);
                                        if(renewed<=0 || life.ElapsedMilliseconds>=ttl*1000)break;
                                        lock(gate)
                                        {
                                            if(activeSocket!=socket || Stopwatch.GetTimestamp()>=expiresAt)break;
                                            Arm(renewed);
                                        }
                                        ttl=renewed;life.Restart();refresh=null;
                                    }
                                    await Task.WhenAny(endOfPipe,Task.Delay(Math.Min(remaining,150),session.Token)).ConfigureAwait(false);
                                }
                            }
                            finally{Withdraw();session.Cancel();}
                        }
                    }
                    finally{Withdraw();}
                }
            }
        }
        static void ObserveFailure(Task task)
        {
            task.ContinueWith(t=>GC.KeepAlive(t.Exception),CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
        async Task Listen(CancellationToken token)
        {
            while(!token.IsCancellationRequested)
            {
                bool granted=false;
                try
                {
                    lock(gate){if(closing)return;if(pipe==null)pipe=CreatePipe();}
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using(var client=Client()){await Serve(client,token,()=>granted=true).ConfigureAwait(false);}
                }
                catch(Exception){ }
                finally{Withdraw();}
                try
                {
                    if(pipe!=null && pipe.IsConnected && !token.IsCancellationRequested)
                        using(var timeout=new CancellationTokenSource(300))
                        using(timeout.Token.Register(pipe.Dispose))
                            await Send(granted?"FD1 END":"FD1 DENY",timeout.Token).ConfigureAwait(false);
                }
                catch(Exception){}
                lock(gate){if(pipe!=null){pipe.Dispose();pipe=null;}}
                if(!token.IsCancellationRequested)await Task.Delay(80).ConfigureAwait(false);
            }
        }
        public void Dispose()
        {
            lock(gate){if(closing)return;closing=true;Withdraw();stop.Cancel();if(pipe!=null)pipe.Dispose();route.Dispose();}
        }
    }
}
