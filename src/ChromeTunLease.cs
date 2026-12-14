using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal sealed class ChromeTunLease : IDisposable
    {
        public sealed class Info { public string lease {get;set;} public string user {get;set;} public string secret {get;set;} public int pid {get;set;} public int port {get;set;} }
        readonly EventWaitHandle signal;
        readonly Process router;
        internal readonly Upstream Route;
        internal bool Active {get {return signal.WaitOne(0) && !router.HasExited;}}
        ChromeTunLease(Info value)
        {
            if(value==null || value.lease==null || !System.Text.RegularExpressions.Regex.IsMatch(value.lease,@"\ALocal\\CodexLink\.Tun\.[a-f0-9]{32}\z") ||
                value.pid<1 || value.port<1 || value.port>65535 || String.IsNullOrEmpty(value.user) || String.IsNullOrEmpty(value.secret))
                throw new IOException("TUN 会话无效。");
            signal=EventWaitHandle.OpenExisting(value.lease, System.Security.AccessControl.EventWaitHandleRights.Synchronize);
            try {router=Process.GetProcessById(value.pid);}
            catch {signal.Dispose();throw;}
            Route=new Upstream {Scheme="http",Host="127.0.0.1",Port=value.port,User=value.user,Secret=value.secret,
                VerifyPeer=socket=>Active && ClashCore.OwnsServerSocket(value.pid,value.port,socket)};
        }
        internal static ChromeTunLease Read(TextReader pipe)
        {
            string line=pipe.ReadLine();
            if(String.IsNullOrEmpty(line) || line.Length>2048) throw new IOException("请先开启 TUN。");
            return new ChromeTunLease(new JavaScriptSerializer().Deserialize<Info>(line));
        }
        public void Dispose(){signal.Dispose();router.Dispose();}
    }
}
