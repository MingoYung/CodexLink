using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal interface ITunSession : IDisposable
    {
        bool Ready { get; }
        Upstream AppRoute { get; }
        PreparedLine.CoreChange NodeChange { get; }
        IDisposable Protect(string executable);
        string ChromeLease();
    }

    internal sealed class GlobalTun : ITunSession
    {
        internal const string Device="CodexLinkTun";
        internal const string Policy="StaticLine";
        PreparedLine line;
        Relay forwarding,downloadIngress,pageIngress,originIngress;
        internal TransferWatch Transfers {get;private set;}
        internal Uri PageProxy {get{return pageIngress.Endpoint;}}
        TunFence physicalGuard;
        readonly object networkGate=new object();
        volatile bool networkStopped;
        Exception networkError;
        const int NetworkCheckMs=750;
        const int MaxExitFailures=3;
        int exitFailures;
        EventWaitHandle globalOwner;
        UuRemoteRoute uu;
        volatile bool exitPaused;
        internal bool UsesSystemProxy {get;private set;}
        volatile bool watchesTransfers;
        internal bool WatchesTransfers {get{return watchesTransfers;}private set{watchesTransfers=value;}}
        internal int SystemProxyPort {get;private set;}
        SystemProxyLease systemProxy;
        internal bool ExitPaused { get { return exitPaused; } }
        internal Uri ArtifactProxy {get {return downloadIngress.Endpoint;}}
        PythonIndex pythonIndex;
        readonly DownloadChannel downloadChannel=new DownloadChannel();
        internal Uri OriginProxy {get{return originIngress.Endpoint;}}
        internal bool HasCommandDownload {get{return downloadChannel.Active;}}
        internal void StopCommandDownloads(){downloadChannel.Dispose();}
        readonly CancellationTokenSource downloadLife=new CancellationTokenSource();
        ClashCore router;
        int interfaceIndex;
        ulong luid;
        EventWaitHandle lease;
        string leaseName;
        public Upstream AppRoute {get { return router.Endpoint; }}
        public PreparedLine.CoreChange NodeChange {get {return line.Core==null ? null : new PreparedLine.CoreChange(line,forwarding,line.Core,null);}}
        public bool Ready
        {
            get
            {
                if(networkStopped || router==null || line==null || !router.IsRunning) return false;
                var upstream=line.Core;
                if(upstream!=null && !upstream.IsRunning && upstream==line.Core) return false;
                return UsesSystemProxy ? systemProxy!=null && systemProxy.Alive : interfaceIndex>0 && HasRoutes(interfaceIndex);
            }
        }
        [DllImport("iphlpapi.dll")] static extern uint GetBestInterfaceEx(byte[] address,out uint index);
        [DllImport("iphlpapi.dll")] static extern uint ConvertInterfaceIndexToLuid(uint index,out ulong luid);

        internal static uint BestInterface(IPAddress ip)
        {
            var sock=new IPEndPoint(ip,0).Serialize();
            var bytes=new byte[sock.Size];
            for(int i=0;i<bytes.Length;i++) bytes[i]=sock[i];
            uint index;
            return GetBestInterfaceEx(bytes,out index)==0 ? index : 0;
        }
        static bool HasRoutes(int index)
        {
            uint ipv6=BestInterface(IPAddress.Parse("2606:4700:4700::1111"));
            return BestInterface(IPAddress.Parse("1.1.1.1"))==index &&
                BestInterface(IPAddress.Parse("203.0.113.31"))==index &&
                (ipv6==0 || ipv6==index);
        }

        internal static Task<ITunSession> Start(Settings settings,string root,CancellationToken stop)
        {
            return StartVerified(settings,root,stop,StaticExit.Verify);
        }
        internal static Task<ITunSession> StartVerified(Settings settings,string root,CancellationToken stop,Func<Uri,Settings,string,CancellationToken,Task> verify)
        {
            return StartSession(settings,root,stop,verify,UuRemoteRoute.Open);
        }

        static bool VpnInterface(NetworkInterface adapter)
        {
            if(adapter.NetworkInterfaceType==NetworkInterfaceType.Tunnel || adapter.NetworkInterfaceType==NetworkInterfaceType.Ppp) return true;
            string name=adapter.Description+" "+adapter.Name;
            return new[]{"Wintun","WireGuard","TAP-Windows","Tailscale","Mihomo","Clash","sing-box"}
                .Any(label=>name.IndexOf(label,StringComparison.OrdinalIgnoreCase)>=0);
        }
        static NetworkInterface PhysicalEgress(out uint outbound,string mode="TUN")
        {
            var ports=NetworkInterface.GetAllNetworkInterfaces();
            if(ports.Any(n=>n.Name.Equals(Device,StringComparison.OrdinalIgnoreCase) && n.OperationalStatus==OperationalStatus.Up))
                throw new IOException("已有 CodexLink TUN 网卡处于使用中。请先关闭上一套助手的 TUN。");
            uint primary=BestInterface(IPAddress.Parse("1.1.1.1"));
            outbound=primary;
            uint other=BestInterface(IPAddress.Parse("203.0.113.31"));
            uint v6=BestInterface(IPAddress.Parse("2606:4700:4700::1111"));
            foreach(var adapter in ports.Where(n=>n.OperationalStatus==OperationalStatus.Up && VpnInterface(n)))
            {
                var ip=adapter.GetIPProperties();
                bool owns4=adapter.Supports(NetworkInterfaceComponent.IPv4) &&
                    (ip.GetIPv4Properties().Index==primary || ip.GetIPv4Properties().Index==other);
                bool owns6=v6!=0 && adapter.Supports(NetworkInterfaceComponent.IPv6) && ip.GetIPv6Properties().Index==v6;
                if(owns4 || owns6)
                    throw new IOException("另一套 VPN 正在承担公网流量（"+adapter.Name+"）。助手已停止开启 "+mode+"，当前 VPN 可继续使用。");
            }
            var physical=ports.FirstOrDefault(n=>n.OperationalStatus==OperationalStatus.Up &&
                n.Supports(NetworkInterfaceComponent.IPv4) && n.GetIPProperties().GetIPv4Properties().Index==primary);
            if(physical==null) throw new IOException("Windows 没有可用的默认出口网卡。");
            var resolvers=physical.GetIPProperties().DnsAddresses.Where(ip=>!IPAddress.IsLoopback(ip) &&
                !ip.IsIPv6LinkLocal && !ip.IsIPv6SiteLocal).Select(ip=>ip.ToString()).Distinct().ToArray();
            if(resolvers.Length==0) throw new IOException("默认网卡没有可用的 DNS 服务器。请先检查本机网络。");
            return physical;
        }
        static async Task<ITunSession> StartSession(Settings settings,string root,CancellationToken stop,
            Func<Uri,Settings,string,CancellationToken,Task> verify,Func<UuRemoteRoute> openUu)
        {
            using(var identity=WindowsIdentity.GetCurrent())
                if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("Windows 需要管理员权限创建 TUN。请退出助手，从桌面快捷方式选择「以管理员身份运行」。");

            var instance=new GlobalTun { WatchesTransfers=true };
            try
            {
                instance.globalOwner=TunFence.AcquireGlobalOwner();
                if(TunFence.RecoverLegacyUnderOwner()>0) TunFence.FlushDns();
                uint outbound;
                var physical=PhysicalEgress(out outbound);
                string coreImage=ClashCore.VerifiedImage(root);
                instance.line=await PreparedLine.Open(settings,root,stop).ConfigureAwait(false);
                int self;
                using(var process=Process.GetCurrentProcess()) self=process.Id;
                instance.forwarding=new Relay(instance.line.Upstream,pid=>pid==self ||
                    (instance.router!=null && instance.router.ProcessId==pid && instance.router.IsRunning),false,0,self);
                try {await verify(instance.forwarding.Endpoint,settings,root,stop).ConfigureAwait(false);}
                catch(Exception error) {
                    stop.ThrowIfCancellationRequested();
                    string reason=error is System.Security.SecurityException ? "核验服务报告出口地区不在美国。" :
                        "可先点「同步节点配置」再试。服务商可能保留端口并更换连接参数。";
                    // The controller displays GetBaseException(), so keep this phase-specific status at the leaf.
                    throw new IOException("专线启动前核验失败，助手尚未接管网络。"+reason);
                }
                instance.uu=openUu();
                stop.ThrowIfCancellationRequested();
                uint currentOutbound;
                if(PhysicalEgress(out currentOutbound).Id!=physical.Id || currentOutbound!=outbound)
                    throw new IOException("启动核验期间 Windows 出口网卡发生变化。请在线路稳定后重试。");
                instance.physicalGuard=TunFence.OpenGlobalTransport(coreImage);
                instance.physicalGuard.BlockDirectTraffic();
                instance.Transfers=new TransferWatch(instance.downloadLife.Token);
                instance.forwarding.LargeTransfer=instance.Transfers.Observe;
                Upstream artifacts=null,pages=null;
                instance.router=await Task.Run(()=>ClashCore.StartConfigured(root,(port,user,password)=>
                {
                    artifacts=PrivateListener(port);
                    pages=PrivateListener(port,artifacts.Port);
                    var config=Configuration(port,user,password,instance.forwarding.Endpoint.Port,artifacts,pages,coreImage);
                    instance.uu.Configure(config,physical.Name);
                    return ClashCore.ConfigEnvironment(new JavaScriptSerializer(),config);
                }),stop).ConfigureAwait(false);
                instance.downloadIngress=PrivateRelay(instance.router,artifacts,self,instance.downloadChannel);
                instance.pageIngress=PrivateRelay(instance.router,pages,self);
                var timer=Stopwatch.StartNew();
                while(timer.ElapsedMilliseconds<9000 && instance.router.IsRunning)
                {
                    stop.ThrowIfCancellationRequested();
                    var adapter=NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n=>n.Name==Device && n.OperationalStatus==OperationalStatus.Up);
                    if(adapter!=null)
                    {
                        int index=adapter.GetIPProperties().GetIPv4Properties().Index;
                        if(HasRoutes(index) && ConvertInterfaceIndexToLuid((uint)index,out instance.luid)==0)
                        {instance.interfaceIndex=index;break;}
                    }
                    await Task.Delay(120,stop).ConfigureAwait(false);
                }
                if(!instance.Ready) throw new IOException("Windows 未确认 TUN 接管 IPv4 和 IPv6 路由。请检查其他 VPN 或网卡冲突。");
                await verify(instance.forwarding.Endpoint,settings,root,stop).ConfigureAwait(false);
                instance.physicalGuard.AllowTunnel(instance.luid);
                ulong physicalLuid;
                if(instance.uu.Images.Any() && ConvertInterfaceIndexToLuid(outbound,out physicalLuid)==0)
                    instance.physicalGuard.AllowPhysicalApplications(instance.uu.Images,physicalLuid);
                instance.OpenServices(self,root);
                stop.ThrowIfCancellationRequested();
                if(!instance.Ready) throw new IOException("TUN 启动期间路由已中断，请检查网络后重试。");
                instance.WatchExit(verify,settings,root);
                instance.WatchNetwork();
                return instance;
            }
            catch {instance.Dispose();throw;}
        }
        void OpenServices(int self,string root)
        {
            leaseName=@"Local\CodexLink.Tun."+Guid.NewGuid().ToString("N");
            lease=new EventWaitHandle(true,EventResetMode.ManualReset,leaseName);
            originIngress=new Relay(AppRoute,pid=>pid==self || downloadChannel.Allows(pid));
            downloadChannel.Start(OriginProxy,ArtifactProxy,()=>!exitPaused && Ready);
            pythonIndex=new PythonIndex(originIngress.Endpoint,null,ArtifactProxy,Path.Combine(root,"downloads","wheels"),()=>WatchesTransfers);
            Route.ConfigurePublicDownloads=pythonIndex.Configure;
        }
        internal void SetSmart(bool enabled)
        {
            if(!UsesSystemProxy) throw new InvalidOperationException("此会话使用 TUN。");
            WatchesTransfers=enabled;
            forwarding.LargeTransfer=enabled?(Action<string,bool,long>)Transfers.Observe:null;
        }

        internal static Task<ITunSession> StartSystem(Settings settings,string root,CancellationToken stop,bool smart)
        {
            return StartSystemVerified(settings,root,stop,smart,StaticExit.Verify);
        }
        internal static async Task<ITunSession> StartSystemVerified(Settings settings,string root,CancellationToken stop,bool smart,
            Func<Uri,Settings,string,CancellationToken,Task> verify)
        {
            var instance=new GlobalTun {UsesSystemProxy=true,WatchesTransfers=smart};
            try
            {
                instance.globalOwner=TunFence.AcquireGlobalOwner();
                if(TunFence.RecoverLegacyUnderOwner()>0) TunFence.FlushDns();
                bool keepFence=!settings.AllowUnproxied;
                uint outbound=0;
                string mode=smart?"智能模式":"常规模式";
                var physical=keepFence?PhysicalEgress(out outbound,mode):null;
                string image=ClashCore.VerifiedImage(root);
                instance.line=await PreparedLine.Open(settings,root,stop).ConfigureAwait(false);
                int self;
                using(var process=Process.GetCurrentProcess()) self=process.Id;
                instance.forwarding=new Relay(instance.line.Upstream,pid=>pid==self ||
                    (instance.router!=null && instance.router.IsRunning && instance.router.ProcessId==pid),false,0,self);
                await verify(instance.forwarding.Endpoint,settings,root,stop).ConfigureAwait(false);
                instance.Transfers=new TransferWatch(instance.downloadLife.Token);
                if(smart) instance.forwarding.LargeTransfer=instance.Transfers.Observe;
                Upstream files=null,pages=null;int systemPort=0;
                instance.uu=UuRemoteRoute.Open();
                instance.router=await Task.Run(()=>ClashCore.StartConfigured(root,(port,user,password)=>{
                    files=PrivateListener(port);
                    pages=PrivateListener(port,files.Port);
                    systemPort=PrivateListener(port,files.Port,pages.Port).Port;
                    var cfg=SystemConfiguration(port,user,password,instance.forwarding.Endpoint.Port,files,pages,image,systemPort,instance.uu.Images);
                    return ClashCore.ConfigEnvironment(new JavaScriptSerializer(),cfg);
                }),stop).ConfigureAwait(false);
                instance.downloadIngress=PrivateRelay(instance.router,files,self,instance.downloadChannel);
                instance.pageIngress=PrivateRelay(instance.router,pages,self);
                var publicProxy=new Uri("http://127.0.0.1:"+systemPort);
                using(var socket=new TcpClient())
                {
                    await socket.ConnectAsync(IPAddress.Loopback,systemPort).ConfigureAwait(false);
                    if(!ClashCore.OwnsServerSocket(instance.router.ProcessId,systemPort,socket))
                        throw new IOException("系统代理端口未由当前专线内核监听。");
                }
                if(keepFence)
                {
                    uint again;
                    if(PhysicalEgress(out again,mode).Id!=physical.Id || outbound!=again) throw new IOException("核验期间系统出口发生变化，请重试。");
                    instance.physicalGuard=TunFence.OpenGlobalTransport(image);
                    ulong physicalLuid;
                    if(instance.uu.Images.Any() && ConvertInterfaceIndexToLuid(outbound,out physicalLuid)==0)
                        instance.physicalGuard.AllowPhysicalApplications(instance.uu.Images,physicalLuid);
                    instance.physicalGuard.BlockDirectTraffic();
                }
                await verify(publicProxy,settings,root,stop).ConfigureAwait(false);
                instance.OpenServices(self,root);
                stop.ThrowIfCancellationRequested();
                instance.systemProxy=await SystemProxyLease.Start(systemPort,stop).ConfigureAwait(false);
                instance.SystemProxyPort=systemPort;
                stop.ThrowIfCancellationRequested();
                if(!instance.Ready) throw new IOException("系统代理启动期间内核已退出。");
                instance.WatchNetwork();
                instance.WatchExit(verify,settings,root);
                return instance;
            }
            catch {instance.Dispose();throw;}
        }
        // The dispatcher can be busy closing an account or waiting for an operation.
        // Release the machine-wide resources independently. Per-app guards remain with their jobs.
        async void WatchNetwork()
        {
            var stop=downloadLife.Token;
            try
            {
                while(!networkStopped)
                {
                    await Task.Delay(NetworkCheckMs,stop).ConfigureAwait(false);
                    if(!Ready) break;
                    lock(networkGate)
                    {
                        if(networkStopped) return;
                        if(physicalGuard!=null && !physicalGuard.BlockIntact()) break;
                    }
                }
            }
            catch(OperationCanceledException) {return;}
            catch(Exception) { /* A failed process/route query also invalidates this session. */ }
            if(!stop.IsCancellationRequested) StopNetwork();
        }

        async void WatchExit(Func<Uri,Settings,string,CancellationToken,Task> verify,Settings settings,string root)
        {
            var stop=downloadLife.Token;
            var publicRelay=forwarding;
            try {
                while(!stop.IsCancellationRequested && !networkStopped){
                    await Task.Delay(exitPaused?20000:300000,stop).ConfigureAwait(false);
                    if(networkStopped) return;
                    bool pause=false;
                    try {await verify(publicRelay.Endpoint,settings,root,stop).ConfigureAwait(false);}
                    catch(Exception){stop.ThrowIfCancellationRequested();pause=true;}
                    stop.ThrowIfCancellationRequested();
                    ApplyExitCheck(pause);
                }
            } catch(OperationCanceledException){} catch(ObjectDisposedException){}
        }

        void ApplyExitCheck(bool failed)
        {
            if(networkStopped) return;
            exitFailures=failed?exitFailures+1:0;
            if(exitFailures>=MaxExitFailures) {StopNetwork();return;}
            if(failed==exitPaused) return;
            forwarding.SetApplicationPaused(failed);
            downloadIngress.SetApplicationPaused(failed);
            if(originIngress!=null) originIngress.SetApplicationPaused(failed);
            pageIngress.SetApplicationPaused(failed);
            exitPaused=failed;
        }

        internal static Upstream PrivateListener(params int[] reserved)
        {
            int port;
            do {port=ClashCore.ChoosePort();} while(Array.IndexOf(reserved,port)>=0);
            return new Upstream{Scheme="http",Host="127.0.0.1",Port=port,User="private-"+Guid.NewGuid().ToString("N"),
                Secret=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N")};
        }
        internal static Relay PrivateRelay(ClashCore core,Upstream upstream,int ownerPid,DownloadChannel channel=null)
        {
            upstream.VerifyPeer=socket=>core.IsRunning && ClashCore.OwnsServerSocket(core.ProcessId,upstream.Port,socket);
            return new Relay(upstream,pid=>pid==ownerPid || (channel!=null && channel.Allows(pid)));
        }
        static object Listener(string name,Upstream route)
        {
            return new {name=name,type="http",listen=route.Host,port=route.Port,users=new[]{new{username=route.User,password=route.Secret}}};
        }

        internal static Dictionary<string,object> Configuration(int port,string user,string password,int relay,Upstream artifacts,
            Upstream pages,string coreImage)
        {
            if(string.IsNullOrWhiteSpace(coreImage) || coreImage.Contains(",")) throw new IOException("内核路径无法用于 TUN 分流。");
            const string quiet="ProtectedLine";
            var rules=new List<string>{"AND,((IN-NAME,PublicArtifacts),(DOMAIN,mirrors.tuna.tsinghua.edu.cn),(DST-PORT,443)),DIRECT",
                "IN-NAME,PublicArtifacts,REJECT"};
            foreach(string domain in EdgePages.Hosts)
                rules.Add("AND,((IN-NAME,PublicPages),(DOMAIN,"+domain+"),(DST-PORT,443)),DIRECT");
            rules.AddRange(new[]{"IN-NAME,PublicPages,REJECT","IN-TYPE,HTTPS,"+quiet,"IN-TYPE,HTTP,"+quiet,
                "PROCESS-PATH,"+coreImage+",DIRECT","NETWORK,UDP,REJECT","PROCESS-NAME,chrome.exe,"+quiet,
                "PROCESS-NAME,Antigravity.exe,"+quiet,"PROCESS-NAME,language_server.exe,"+quiet,
                @"PROCESS-PATH-REGEX,(?i)[\\/](antigravity|google)[\\/],"+quiet,"MATCH,"+Policy});
            // Vault validates the public addresses of its API and node-maintenance endpoints.
            // Both names still resolve through dedicated DoH and follow the protected application route.
            var encryptedDns=new[]{"https://1.1.1.1/dns-query#"+quiet,"https://8.8.8.8/dns-query#"+quiet};
            var realNames=new List<string>{"api.deepseek.com","my.vip16888.com"};
            if(FoldDeskRoute.SignalCapable(FoldDeskRoute.SignalReleaseSha256))realNames.Add(FoldDeskSignalDns.Host);

            return new Dictionary<string,object> {
                {"port",port},{"bind-address","127.0.0.1"},{"allow-lan",false},{"skip-auth-prefixes",new string[0]},
                {"authentication",new[]{user+":"+password}},{"log-level","silent"},{"ipv6",true},{"mode","rule"},
                {"find-process-mode","always"},{"geo-auto-update",false},{"external-controller",""},
                {"profile",new Dictionary<string,object>{{"store-selected",false},{"store-fake-ip",false}}},
                {"proxies",new object[]{new {name=Policy,type="http",server="127.0.0.1",port=relay,username=Relay.TrafficMarker,password=Relay.TrafficMarker},
                    new {name=quiet,type="http",server="127.0.0.1",port=relay}}},
                {"listeners",new[]{Listener("PublicArtifacts",artifacts),Listener("PublicPages",pages)}},
                {"tun",new Dictionary<string,object>{{"enable",true},{"device",Device},{"stack","mixed"},{"auto-route",true},
                    {"strict-route",true},{"auto-detect-interface",true},{"mtu",1500},{"inet6-address",new[]{"fd75:63:78:1::1/126"}},
                    {"dns-hijack",new[]{"any:53","tcp://any:53"}}}},
                {"dns",new Dictionary<string,object>{{"enable",true},{"ipv6",true},{"enhanced-mode","fake-ip"},{"fake-ip-filter",realNames.ToArray()},
                    {"nameserver",encryptedDns},{"default-nameserver",new[]{"1.1.1.1"}},{"proxy-server-nameserver",encryptedDns},{"direct-nameserver",encryptedDns}}},
                {"sniffer",new Dictionary<string,object>{{"enable",true},{"parse-pure-ip",true},{"force-dns-mapping",true},{"override-destination",false},
                    {"sniff",new Dictionary<string,object>{{"TLS",new {ports=new[]{443,8443}}},{"QUIC",new {ports=new[]{443,8443}}}}}}},
                {"rules",rules.ToArray()}
            };
        }

        internal static Dictionary<string,object> SystemConfiguration(int port,string user,string password,int relay,
            Upstream files,Upstream pages,string coreImage,int systemPort,IEnumerable<string> uuImages)
        {
            var config=Configuration(port,user,password,relay,files,pages,coreImage);
            config.Remove("tun");
            config.Remove("sniffer");
            var dns=(Dictionary<string,object>)config["dns"];
            dns["enhanced-mode"]="redir-host";
            dns.Remove("fake-ip-filter");
            var listeners=((object[])config["listeners"]).ToList();
            listeners.Add(new {name="WindowsProxy",type="http",listen="127.0.0.1",port=systemPort,users=new object[0]});
            config["listeners"]=listeners.ToArray();
            var rules=((string[])config["rules"]).ToList();
            int at=rules.IndexOf("IN-TYPE,HTTPS,ProtectedLine");
            if(at<0) throw new InvalidOperationException("缺少专线规则。");
            foreach(string path in uuImages)
                rules.Insert(at++,"AND,((IN-NAME,WindowsProxy),(PROCESS-PATH,"+path+")),DIRECT");
            // Both presets keep this listener and all open sockets. The local relay toggles observation.
            rules.Insert(at,"IN-NAME,WindowsProxy,"+Policy);
            config["rules"]=rules.ToArray();
            return config;
        }

        static bool IsProductTree(string executable)
        {
            string folder=Path.GetDirectoryName(Path.GetFullPath(executable));
            return Path.GetFileName(folder).Equals("Antigravity",StringComparison.OrdinalIgnoreCase) ||
                (folder.IndexOf(@"\WindowsApps\OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)>=0 &&
                 Path.GetFileName(folder).Equals("app",StringComparison.OrdinalIgnoreCase));
        }
        public IDisposable Protect(string executable)
        {return ProtectBundle(executable,new string[0]);}

        internal IDisposable ProtectBundle(string executable,IEnumerable<string> launchers)
        {
            if(!Ready) throw new IOException("专线尚未就绪。");
            ulong? allowedInterface=UsesSystemProxy ? (ulong?)null : luid;
            var files=new HashSet<string>(launchers,StringComparer.OrdinalIgnoreCase) {executable};
            if(!IsProductTree(executable)) return TunFence.Protect(files,allowedInterface);
            var pending=new Stack<string>();
            pending.Push(Path.GetDirectoryName(Path.GetFullPath(executable)));
            while(pending.Count!=0)
            {
                var path=pending.Pop();
                files.UnionWith(Directory.EnumerateFiles(path,"*.exe",SearchOption.TopDirectoryOnly));
                foreach(var sub in Directory.EnumerateDirectories(path))
                    if((File.GetAttributes(sub)&FileAttributes.ReparsePoint)==0) pending.Push(sub);
            }
            return TunFence.Protect(files,allowedInterface);
        }

        public string ChromeLease()
        {
            if(!Ready) throw new IOException("专线尚未就绪。");
            // Written once to the child guard's inherited anonymous pipe. Never persisted or logged.
            return new JavaScriptSerializer().Serialize(new {lease=leaseName,pid=router.ProcessId,port=AppRoute.Port,
                user=AppRoute.User,secret=AppRoute.Secret});
        }

        void StopNetwork()
        {
            lock(networkGate)
            {
                if(networkStopped) return;
                networkStopped=true;
                Action<Action> close=action=>{
                    try {action();} catch(Exception error) {if(networkError==null) networkError=error;}
                };
                if(lease!=null) close(()=>lease.Reset());
                if(router!=null) close(router.Dispose);
                if(physicalGuard!=null) close(physicalGuard.CloseTransport);
                if(systemProxy!=null) close(systemProxy.Dispose);
                close(StopCommandDownloads);
                if(!UsesSystemProxy && physicalGuard!=null) close(()=>TunFence.FlushDns());
            }
        }

        public void Dispose()
        {
            try { CloseResources(); }
            finally { if(globalOwner!=null) {globalOwner.Dispose();globalOwner=null;} }
        }
        void CloseResources()
        {
            Exception firstError=null;
            Action<Action> close=action=>{
                try {action();} catch(Exception error) {if(firstError==null) firstError=error;}
            };
            StopNetwork();
            firstError=networkError;
            close(downloadLife.Cancel);
            if(lease!=null) close(()=>{lease.Dispose();lease=null;});
            if(pythonIndex!=null) {
                if(Route.ConfigurePublicDownloads==pythonIndex.Configure) Route.ConfigurePublicDownloads=null;
                close(()=>{pythonIndex.Dispose();pythonIndex=null;});
            }
            if(downloadIngress!=null) close(downloadIngress.Dispose);
            if(pageIngress!=null) close(pageIngress.Dispose);
            if(originIngress!=null) close(originIngress.Dispose);
            if(forwarding!=null) close(forwarding.Dispose);
            if(line!=null) close(line.Dispose);
            if(uu!=null) close(()=>{uu.Dispose();uu=null;});
            if(firstError!=null) throw firstError;
        }
    }
}
