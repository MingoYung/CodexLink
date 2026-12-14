using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexLink
{
    // A separate backend job. Its control plane and configuration are never
    // shared with a user's running Clash GUI.
    internal sealed class ClashCore : IDisposable
    {
        private const string ReleaseDirectory = "clash-verge-2.4.3";
        private const string ImageName = "verge-mihomo.exe";
        private const string ImageHash = "5107a529626241e4cc68feb33b0250d5cc1531cdc4ab1b0392b3b5b163769202";
        private static readonly object extractGate = new object();
        private readonly ManagedSession job;
        private readonly string runtime;
        public string Name { get { return "Clash Verge Rev 2.4.3 (Mihomo v1.19.15)"; } }
        public int ProcessId { get { return job.RootProcessId; } }
        public bool IsRunning { get { return job.IsRootRunning; } }
        public Upstream Endpoint { get; private set; }

        private ClashCore(ManagedSession owner,string runtimePath,Upstream route)
        {
            job=owner; runtime=runtimePath; Endpoint=route;
            route.VerifyPeer=OwnsServerSocket;
        }

        public static ClashCore Start(string nodeJson,string dataRoot)
        {
            if (String.IsNullOrWhiteSpace(nodeJson) || nodeJson.Length > 32768)
                throw new ArgumentException("专用节点配置为空或超长。");
            var serializer=new JavaScriptSerializer();
            var node=serializer.DeserializeObject(nodeJson) as Dictionary<string,object>;
            object name;
            if(node==null || !node.TryGetValue("name",out name) || !String.Equals(name as string,"CodexEgress",StringComparison.Ordinal))
                throw new ArgumentException("专用节点名称无效，请重新导入。");
            return StartConfigured(dataRoot,(port,user,password) => CoreEnvironment(serializer,node,port,user,password));
        }

        internal static ClashCore StartConfigured(string dataRoot,Func<int,string,string,Dictionary<string,string>> environment)
        {
            string baseDir=CoreDirectory(dataRoot);
            Directory.CreateDirectory(baseDir);
            lock(extractGate)
            using(var verified=OpenVerifiedExecutable(baseDir))
            {
                // Windows identifies the process by its resolved image, even when the data directory is a junction.
                string executable=WindowsPath.FromHandle(verified.SafeFileHandle);
                // Keep the image read-locked while CreateProcess opens it.
                for(int attempt=0; attempt<2; attempt++)
                {
                    int port=ChoosePort();
                    string user="codex-" + RandomHex(8), password=RandomHex(32);
                    var env=environment(port,user,password);
                    string path=Directory.CreateDirectory(Path.Combine(baseDir,"run-" + Guid.NewGuid().ToString("N"))).FullName;
                    ManagedSession session=null;
                    try
                    {
                        session=ManagedSession.StartCore(executable,"-d \"" + path + "\"",baseDir,env);
                        var timer=Stopwatch.StartNew();
                        while(timer.ElapsedMilliseconds<8000 && session.IsRunning)
                        {
                            if(SocketOwner.LoopbackListener(port,session.RootProcessId)==session.RootProcessId)
                                return new ClashCore(session,path,new Upstream { Scheme="http",Host="127.0.0.1",Port=port,User=user,Secret=password });
                            Thread.Sleep(35);
                        }
                        int? code=session.RootExitCode;
                        if(attempt==1) throw new InvalidOperationException(code.HasValue ?
                            "内置节点进程提前结束（退出码 " + code + "）。请核对节点协议和参数。" :
                            "内置节点未能建立专属回环监听，请重试。");
                    }
                    catch
                    {
                        if(session!=null) session.Dispose();
                        CleanRuntime(path);
                        throw;
                    }
                    if(session!=null) session.Dispose();
                    CleanRuntime(path);
                }
            }
            throw new InvalidOperationException("内置节点无法启动。");
        }

        private static Dictionary<string,string> CoreEnvironment(JavaScriptSerializer serializer,Dictionary<string,object> node,
            int port,string user,string password)
        {
            var config=new Dictionary<string,object> {
                {"port",port},{"socks-port",0},{"mixed-port",0},{"redir-port",0},{"tproxy-port",0},
                {"allow-lan",false},{"bind-address","127.0.0.1"},{"ipv6",false},{"mode","rule"},
                {"lan-allowed-ips",new[]{"127.0.0.1/32"}},{"skip-auth-prefixes",new string[0]},
                {"authentication",new[]{user + ":" + password}},{"log-level","silent"},
                {"find-process-mode","off"},{"geo-auto-update",false},
                {"external-controller",""},{"external-controller-tls",""},{"external-controller-unix",""},{"external-controller-pipe",""},
                {"tun",new Dictionary<string,object>{{"enable",false}}},
                {"dns",new Dictionary<string,object>{{"enable",false}}},
                {"profile",new Dictionary<string,object>{{"store-selected",false},{"store-fake-ip",false}}},
                {"proxies",new object[]{node}},{"rules",new[]{"MATCH,CodexEgress"}}
            };
            return ConfigEnvironment(serializer,config);
        }

        internal static Dictionary<string,string> ConfigEnvironment(JavaScriptSerializer serializer,Dictionary<string,object> config)
        {
            var env=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(string key in Environment.GetEnvironmentVariables().Keys)
                if(key.StartsWith("CLASH_",StringComparison.OrdinalIgnoreCase) || key.StartsWith("MIHOMO_",StringComparison.OrdinalIgnoreCase))
                    env[key]=null;
            foreach(string key in new[]{"HTTP_PROXY","HTTPS_PROXY","ALL_PROXY","NO_PROXY","SSLKEYLOGFILE","SAFE_PATHS","SKIP_SAFE_PATH_CHECK"})
                env[key]=null;
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(serializer.Serialize(config)));
            if(encoded.Length >= 32767) throw new ArgumentException("此节点参数超过 Windows 进程变量长度限制。请缩小节点配置或使用 Clash 混合端口。");
            env["CLASH_CONFIG_STRING"] = encoded;
            return env;
        }
        internal static int ChoosePort()
        {
            var listener=new TcpListener(IPAddress.Loopback,0);
            try { listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }
        private static string RandomHex(int length)
        {
            byte[] bytes=new byte[length];
            using(var rng=RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
        }
        private static string Hash(Stream stream)
        {
            using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
        }
        private static string CoreDirectory(string root)
        {
            return Path.Combine(Path.GetFullPath(root),"mihomo",ReleaseDirectory);
        }

        internal static string InspectImage(string root)
        {
            string path=Path.Combine(CoreDirectory(root),ImageName);
            if(!File.Exists(path)) return "missing";
            try { using(var image=TryVerified(path,ImageHash)) return image==null ? "corrupt" : "verified"; }
            catch(IOException) {return "unreadable";}
            catch(UnauthorizedAccessException) {return "unreadable";}
        }
        internal static void RestoreImage(string root)
        {
            string dir=Directory.CreateDirectory(CoreDirectory(root)).FullName;
            lock(extractGate) using(OpenVerifiedExecutable(dir,true)) { }
        }
        internal static string VerifiedImage(string root)
        {
            var dir=Directory.CreateDirectory(CoreDirectory(root)).FullName;
            lock(extractGate) using(var file=OpenVerifiedExecutable(dir)) return WindowsPath.FromHandle(file.SafeFileHandle);
        }
        private static FileStream OpenVerifiedExecutable(string dir,bool force=false)
        {
            string dest=Path.Combine(dir,ImageName);
            FileStream existing=force ? null : TryVerified(dest,ImageHash);
            if(existing!=null) return existing;
            // Public builds use an independently supplied executable. Verify it
            // under a read lock, then verify the staged copy before activation.
            var source=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"runtime",ImageName);
            using(var shipped=TryVerified(source,ImageHash))
            {
                if(shipped==null) throw new InvalidDataException("缺少匹配的 Mihomo 内核，请按 README 准备 runtime 下的 verge-mihomo.exe。");
                shipped.Position=0;
                return InstallImage(shipped,dest,ImageHash);
            }
        }

        private static FileStream InstallImage(Stream source,string dest,string digest)
        {
            string staging=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var output=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None)) source.CopyTo(output);
                using(var staged=TryVerified(staging,digest))
                    if(staged==null) throw new InvalidDataException("节点内核文件校验失败。");
                if(File.Exists(dest)) File.Replace(staging,dest,null); else File.Move(staging,dest);
                var verified=TryVerified(dest,digest);
                if(verified==null) throw new InvalidDataException("节点内核安装后校验失败。");
                return verified;
            }
            finally { if(File.Exists(staging)) File.Delete(staging); }
        }
        private static FileStream TryVerified(string path,string digest)
        {
            if(!File.Exists(path)) return null;
            var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            try { if(Hash(file)==digest) return file; }
            catch { file.Dispose(); throw; }
            file.Dispose(); return null;
        }

        // Compare the server-side row, after the TCP connect and before any
        // upstream secret or application bytes can be sent to a recycled port.
        public bool OwnsServerSocket(TcpClient connected)
        {
            return job.ContainsProcess(ProcessId) && OwnsServerSocket(ProcessId,Endpoint.Port,connected);
        }

        internal static bool OwnsServerSocket(int pid,int port,TcpClient connected)
        {
            var remote=connected.Client.RemoteEndPoint as IPEndPoint;
            var local=connected.Client.LocalEndPoint as IPEndPoint;
            return remote!=null && local!=null && remote.Port==port &&
                IsV4Loopback(remote.Address) && IsV4Loopback(local.Address) &&
                pid>0 && SocketOwner.LoopbackConnection(remote.Port,local.Port)==pid;
        }
        private static bool IsV4Loopback(IPAddress ip)
        {
            return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).Equals(IPAddress.Loopback);
        }
        private static void CleanRuntime(string path)
        {
            // Windows can release the process image before the last cache handle.
            // Remove only the expected file and the empty directory we created.
            for(int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if(!Directory.Exists(path)) return;
                    File.Delete(Path.Combine(path,"cache.db"));
                    Directory.Delete(path,false);
                    return;
                }
                catch(IOException) {} catch(UnauthorizedAccessException) {}
                if(attempt < 7) Thread.Sleep(30 + 15 * attempt);
            }
        }
        public void Dispose()
        {
            try { string detail; job.TryStop(0,2000,out detail); }
            // A failed membership query still releases the kill-on-close job.
            catch(System.ComponentModel.Win32Exception) {}
            finally { job.Dispose(); CleanRuntime(runtime); }
        }
    }
}
