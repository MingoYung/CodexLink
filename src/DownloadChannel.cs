using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    // Only the installed helper in this logon may use a slot. The caller writes
    // its own output file. No path, browser cookie or upstream secret crosses IPC.
    internal sealed class DownloadChannel : IDisposable
    {
        const int Slots=4;
        readonly object gate=new object();
        readonly List<NamedPipeServerStream> pipes=new List<NamedPipeServerStream>();
        readonly Dictionary<int,SafeFileHandle> clients=new Dictionary<int,SafeFileHandle>();
        volatile bool stopped;
        Func<bool> ready;

        static string PipeName()
        {
            using(var account=WindowsIdentity.GetCurrent())
            using(var self=Process.GetCurrentProcess())
            using(var sha=SHA256.Create())
                return "CodexLink.Download.1."+account.User.Value+"."+self.SessionId+"."+
                    BitConverter.ToString(sha.ComputeHash(Encoding.Unicode.GetBytes(
                        typeof(DownloadChannel).Assembly.Location.ToUpperInvariant()))).Replace("-","").Substring(0,24);
        }
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);

        [DllImport("kernel32.dll",SetLastError=true)]
        static extern SafeFileHandle OpenProcess(uint access,bool inherit,int pid);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(SafeFileHandle handle,int flags,StringBuilder path,ref int count);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool ProcessIdToSessionId(int pid,out int session);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeFileHandle handle,uint milliseconds);
        [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(SafeFileHandle process,uint access,out SafeFileHandle token);

        // QUERY_LIMITED_INFORMATION and SYNCHRONIZE only. The app can be elevated while its caller is not.
        static bool SameImage(SafeFileHandle peer,int pid)
        {
            int session;
            string image=typeof(DownloadChannel).Assembly.Location;
            int count=image.Length+32;
            var path=new StringBuilder(count);
            SafeFileHandle token;
            if(peer.IsInvalid || WaitForSingleObject(peer,0)!=258 || !ProcessIdToSessionId(pid,out session) ||
                !QueryFullProcessImageName(peer,0,path,ref count) || !String.Equals(path.ToString(),image,StringComparison.OrdinalIgnoreCase) ||
                !OpenProcessToken(peer,8,out token))return false;
            using(token)
            using(var account=new WindowsIdentity(token.DangerousGetHandle()))
            using(var current=WindowsIdentity.GetCurrent())
            using(var self=Process.GetCurrentProcess())
                return session==self.SessionId && current.User.Equals(account.User);
        }

        internal bool Active {get{lock(gate)return !stopped && clients.Count>0;}}
        internal bool Allows(int pid)
        {
            lock(gate){
                SafeFileHandle peer;
                try {return !stopped && clients.TryGetValue(pid,out peer) && WaitForSingleObject(peer,0)==258 && ready();}
                catch(Exception){return false;}
            }
        }
        internal void Start(Uri origin,Uri files,Func<bool> available)
        {
            ready=available;
            var acl=new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                PipeAccessRights.FullControl,AccessControlType.Deny));
            using(var user=WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(user.User,PipeAccessRights.FullControl,AccessControlType.Allow));
            string name=PipeName();
            var ports=new byte[8];
            Buffer.BlockCopy(BitConverter.GetBytes(origin.Port),0,ports,0,4);
            Buffer.BlockCopy(BitConverter.GetBytes(files.Port),0,ports,4,4);
            try {
                for(int i=0;i<Slots;i++)
                    pipes.Add(new NamedPipeServerStream(name,PipeDirection.InOut,Slots,PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,256,256,acl));
                foreach(var pipe in pipes) {
                    var listening=Listen(pipe,ports);
                }
            }
            catch(IOException){Dispose();}
            catch(UnauthorizedAccessException){Dispose();}
        }
        async Task Listen(NamedPipeServerStream pipe,byte[] ports)
        {
            while(!stopped)
            {
                bool connected=false;
                try {
                    await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                    connected=true;
                    int pid;
                    if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid) || !ready()) continue;
                    using(var peer=OpenProcess(0x101000,false,pid)) {
                        // Keep the client handle alive for the lease so its PID cannot be recycled.
                        if(!SameImage(peer,pid)) continue;
                        lock(gate) {
                            if(stopped || clients.ContainsKey(pid)) continue;
                            clients.Add(pid,peer);
                        }
                        try {
                            await pipe.WriteAsync(ports,0,ports.Length).ConfigureAwait(false);
                            await pipe.ReadAsync(new byte[1],0,1).ConfigureAwait(false);
                        } finally {lock(gate) clients.Remove(pid);}
                    }
                }
                catch(Exception){if(stopped || !connected)return;}
                finally {
                    // EOF marks IsConnected false. Disconnect the old instance even then, before reusing it.
                    if(connected && !stopped)try{pipe.Disconnect();}catch(Exception){connected=false;}
                }
                if(!connected)return;
            }
        }

        internal static async Task WithService(Func<Uri,Uri,CancellationToken,Task> work)
        {
            using(var pipe=new NamedPipeClientStream(".",PipeName(),PipeDirection.InOut,PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification))
            using(var session=new CancellationTokenSource())
            {
                byte[] ports=new byte[8];
                try {
                    using(var deadline=new CancellationTokenSource(4500))
                    using(deadline.Token.Register(pipe.Dispose)) {
                        await pipe.ConnectAsync(2600).ConfigureAwait(false);
                        int pid;
                        if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid))throw new IOException();
                        using(var peer=OpenProcess(0x101000,false,pid)) if(!SameImage(peer,pid))throw new IOException();
                        int received=0;
                        while(received<ports.Length) {
                            int n=await pipe.ReadAsync(ports,received,ports.Length-received).ConfigureAwait(false);
                            if(n==0)throw new IOException();
                            received+=n;
                        }
                    }
                } catch(Exception) {
                    throw new InvalidOperationException("下载通道不可用。请确认同一版本的专线助手已开启服务，或稍后重试。");
                }
                var monitor=Monitor(pipe,session);
                try {
                    await work(Loopback(ports,0),Loopback(ports,4),session.Token).ConfigureAwait(false);
                }
                finally {pipe.Dispose();}
                await monitor.ConfigureAwait(false);
            }
        }
        static Uri Loopback(byte[] buffer,int index)
        {
            int port=BitConverter.ToInt32(buffer,index);
            if(port<1 || port>65535) throw new InvalidOperationException("下载通道无效。");
            return new Uri("http://127.0.0.1:"+port);
        }
        static async Task Monitor(NamedPipeClientStream pipe,CancellationTokenSource session)
        {
            try {await pipe.ReadAsync(new byte[1],0,1).ConfigureAwait(false);}
            catch(Exception){}
            try {session.Cancel();}catch(ObjectDisposedException){}
        }
        public void Dispose()
        {
            lock(gate){
                if(stopped)return;
                stopped=true;
                clients.Clear();
            }
            foreach(var pipe in pipes)pipe.Dispose();
        }
    }
}
