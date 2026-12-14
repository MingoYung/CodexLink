using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    public sealed class Upstream
    {
        public string Scheme, Host, User, Secret;
        public int Port;
        internal Func<TcpClient,bool> VerifyPeer { get; set; }
        public bool Authenticated { get { return User != null; } }
        public string Label { get { return Scheme + "://" + (Authenticated ? "•••@" : "") + (Host.Contains(":") ? "[" + Host + "]" : Host) + ":" + Port; } }

        public static Upstream Parse(string text)
        {
            Uri uri;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 4096 || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) ||
                (uri.Scheme != "http" && uri.Scheme != "socks5") || String.IsNullOrEmpty(uri.Host) ||
                uri.Port < 1 || uri.Port > 65535 || (uri.AbsolutePath != "/" && uri.AbsolutePath != "") ||
                uri.Query != "" || uri.Fragment != "" || text.Contains("\\"))
                throw new ArgumentException("请输入 HTTP 或 SOCKS5 代理地址和端口，例如 http://127.0.0.1:7890。");
            Upstream proxy = new Upstream { Scheme = uri.Scheme, Host = uri.IdnHost.Trim('[', ']'), Port = uri.Port };
            if (!String.IsNullOrEmpty(uri.UserInfo))
            {
                string[] parts = uri.UserInfo.Split(new char[] { ':' }, 2);
                if (parts.Length != 2 || parts[0].Length == 0)
                    throw new ArgumentException("带认证的代理地址需要同时填写用户名和密码。特殊字符需使用 URL 编码。");
                proxy.User = Uri.UnescapeDataString(parts[0]);
                proxy.Secret = Uri.UnescapeDataString(parts[1]);
                if (proxy.Scheme == "socks5" && (Encoding.UTF8.GetByteCount(proxy.User) > 255 ||
                    Encoding.UTF8.GetByteCount(proxy.Secret) > 255 || proxy.Secret.Length == 0))
                    throw new ArgumentException("SOCKS5 用户名和密码须各为 1 至 255 字节。");
            }
            return proxy;
        }
    }

    public sealed class Relay : IDisposable
    {
        // A live tunnel keeps its generation until both TCP halves close.
        sealed class Generation
        {
            internal Upstream Route;
            internal int Users;
            internal Action Retire;
            internal bool HasConnected;
        }
        Generation current;
        Generation retiring;
        readonly Func<int,bool> allowClient;
        readonly bool acceptSocks;
        readonly int probeProcessId;
        readonly TcpListener listener;
        readonly object gate = new object();
        readonly HashSet<TcpClient> owned = new HashSet<TcpClient>();
        bool stopped,clientsPaused;
        long pauseEpoch;
        readonly HashSet<TcpClient> applicationSockets=new HashSet<TcpClient>();

        internal void SetApplicationPaused(bool pause)
        {
            TcpClient[] close;
            lock(gate)
            {
                if(clientsPaused==pause) return;
                clientsPaused=pause;
                if(!pause) return;
                pauseEpoch++;
                close=new TcpClient[applicationSockets.Count];
                applicationSockets.CopyTo(close);
            }
            foreach(var socket in close) socket.Close();
        }
        bool unrecovered;
        long clientFailures;
        internal long ClientFailureCount { get { lock(gate) return clientFailures; } }
        internal bool HasUnrecoveredFailure {get {lock(gate) return unrecovered;}}
        internal bool IsListening { get { lock(gate) return !stopped && listener.Server.IsBound; } }
        // Keep the current upstream's last successful handshake between requests.
        internal bool HasVerifiedConnection { get { lock(gate) return !stopped && current.HasConnected && !unrecovered; } }
        int active, completed, failed;
        long uploaded, downloaded;
        public long UploadedBytes { get { return Interlocked.Read(ref uploaded); } }
        public long DownloadedBytes { get { return Interlocked.Read(ref downloaded); } }
        string lastFailure = "";
        internal Action<string,bool,long> LargeTransfer {get;set;}
        internal Func<int,bool> ObserveUntaggedClient {get;set;}
        internal const string TrafficMarker="bulk";
        internal const long TrafficThreshold=8L*1024*1024;
        string lastReason = "unknown";
        int lastUpstreamHttp;
        public Uri Endpoint { get; private set; }
        public Relay(Upstream route, Func<int,bool> allowClient, bool acceptSocks = false, int port = 0)
            : this(route,allowClient,acceptSocks,port,0) { }

        internal Relay(Upstream route,Func<int,bool> allowClient,bool acceptSocks,int port,int probeProcessId)
        {
            current = new Generation { Route=route };
            if (allowClient == null) throw new ArgumentNullException("allowClient");
            this.allowClient = allowClient;
            this.acceptSocks = acceptSocks;
            this.probeProcessId = probeProcessId;
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(64);
            Endpoint = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port);
            Task.Run((Func<Task>)Accept);
        }
        public void Snapshot(out int open, out int established, out int failures, out string latest)
        {
            lock (gate) { open = active; established = completed; failures = failed; latest = lastFailure; }
        }
        internal void FailureSnapshot(out string reason,out int upstreamHttp)
        {
            lock(gate) {reason=lastReason;upstreamHttp=lastUpstreamHttp;}
        }
        private sealed class ProxyDenial : IOException
        {
            internal readonly string Reason;
            internal readonly int Status;
            internal ProxyDenial(string reason,string message,int code=0) : base(message)
            {Reason=reason;Status=code;}
        }
        async Task Accept()
        {
            while (true)
            {
                TcpClient child = null;
                try { child = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { lock (gate) { if (stopped) return; } }
                if (child == null) { await Task.Delay(100).ConfigureAwait(false); continue; }
                lock (gate)
                {
                    if (stopped || owned.Count >= 256) { child.Close(); if (stopped) return; continue; }
                    owned.Add(child);
                }
                var ignored = Serve(child);
            }
        }
        static async Task<byte[]> ReadExact(NetworkStream stream, int count)
        {
            var buf = new byte[count];
            for (int i = 0; i < count;)
            {
                int n = await stream.ReadAsync(buf, i, count - i).ConfigureAwait(false);
                if (n == 0) throw new IOException("对端提前关闭连接");
                i += n;
            }
            return buf;
        }
        struct ProxyHeader
        {
            public string Text;
            public ArraySegment<byte> Payload;
        }
        static async Task<ProxyHeader> ReadHeader(NetworkStream stream, byte? first = null)
        {
            const int limit = 16384;
            var bytes = new byte[1024];
            int used = 0, tail = 0;
            if (first.HasValue) { bytes[used++] = first.Value; tail = first.Value; }
            while (used < limit)
            {
                if (used == bytes.Length) Array.Resize(ref bytes, Math.Min(limit, used * 2));
                int read = await stream.ReadAsync(bytes, used, bytes.Length - used).ConfigureAwait(false);
                if (read == 0) throw new IOException("未收到完整的代理响应");
                int end = used + read;
                while (used < end)
                {
                    tail = unchecked((tail << 8) | bytes[used++]);
                    if (tail == 0x0D0A0D0A)
                    {
                        // TLS can arrive in the same packet. Forward it only after the tunnel is admitted.
                        var rest = used < end ? new ArraySegment<byte>(bytes, used, end - used) : default(ArraySegment<byte>);
                        return new ProxyHeader { Text = Encoding.ASCII.GetString(bytes, 0, used), Payload = rest };
                    }
                }
            }
            throw new IOException("代理首部过长");
        }
        static Uri TunnelTarget(string authority)
        {
            Uri target;
            if (authority.IndexOfAny(new char[]{'/','\\','?','#','@'}) >= 0 ||
                !Uri.TryCreate("https://" + authority, UriKind.Absolute, out target) || target.UserInfo != "" ||
                target.Port < 1 || target.Port > 65535 ||
                (target.HostNameType != UriHostNameType.Dns && target.HostNameType != UriHostNameType.IPv4 && target.HostNameType != UriHostNameType.IPv6))
                return null;
            return target;
        }
        static byte[] SocksReply(byte status) { return new byte[]{5,status,0,1,0,0,0,0,0,0}; }
        static async Task<Uri> ReadSocksTarget(NetworkStream input)
        {
            int count = (await ReadExact(input,1).ConfigureAwait(false))[0];
            byte[] methods = await ReadExact(input,count).ConfigureAwait(false);
            bool accepted = Array.IndexOf(methods,(byte)0) >= 0;
            await Write(input,new byte[]{5,accepted ? (byte)0 : (byte)255}).ConfigureAwait(false);
            if (!accepted) return null;

            byte[] cmd = await ReadExact(input,4).ConfigureAwait(false);
            if (cmd[0] != 5 || cmd[1] != 1 || cmd[2] != 0)
            {
                await Write(input,SocksReply(7)).ConfigureAwait(false);
                return null;
            }

            int length = cmd[3] == 1 ? 4 : cmd[3] == 4 ? 16 :
                cmd[3] == 3 ? (await ReadExact(input,1).ConfigureAwait(false))[0] : 0;
            if (length == 0)
            {
                await Write(input,SocksReply(8)).ConfigureAwait(false);
                return null;
            }
            byte[] address = await ReadExact(input,length).ConfigureAwait(false);
            byte[] port = await ReadExact(input,2).ConfigureAwait(false);
            string host = cmd[3] == 3 ? Encoding.ASCII.GetString(address) : new IPAddress(address).ToString();
            if (cmd[3] == 4) host = "[" + host + "]";
            Uri target = TunnelTarget(host + ":" + (port[0] * 256 + port[1]).ToString(CultureInfo.InvariantCulture));
            if (target == null) await Write(input,SocksReply(8)).ConfigureAwait(false);
            return target;
        }
        static Task Write(NetworkStream stream, byte[] bytes) { return stream.WriteAsync(bytes, 0, bytes.Length); }
        static Task WriteText(NetworkStream stream, string text) { return Write(stream, Encoding.ASCII.GetBytes(text)); }
        static string ErrorMessage(Exception ex)
        {
            SocketException socket = ex as SocketException;
            if (socket != null) return "上游 TCP 连接失败（" + socket.SocketErrorCode + "）";
            if (ex is IOException && ex.InnerException is SocketException) return "连接已中断（" + ((SocketException)ex.InnerException).SocketErrorCode + "）";
            return ex is IOException ? ex.Message : "代理握手失败";
        }
        static async Task<ArraySegment<byte>> DialHttp(Upstream upstream, NetworkStream output, string authority)
        {
            string auth = upstream.Authenticated ? "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(upstream.User + ":" + upstream.Secret)) + "\r\n" : "";
            await WriteText(output, "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n" + auth + "\r\n").ConfigureAwait(false);
            var header = await ReadHeader(output).ConfigureAwait(false);
            string[] parts = header.Text.Split(new char[]{' ', '\r', '\n'}, 4);
            int status;
            if (parts.Length < 2 || (parts[0]!="HTTP/1.0" && parts[0]!="HTTP/1.1") || parts[1].Length!=3 ||
                !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out status) || status<100 || status>599)
                throw new IOException("上游返回了无效的 HTTP 响应");
            if (status < 200 || status > 299)
                throw new ProxyDenial(status==407?"auth_required":status==504?"timeout":"unknown",
                    status == 407 ? "上游拒绝代理凭据（HTTP 407）" : "上游拒绝建立隧道（HTTP " + status + "）",status);
            return header.Payload;
        }
        static async Task DialSocks(Upstream upstream, NetworkStream output, Uri target)
        {
            byte method = (byte)(upstream.Authenticated ? 2 : 0);
            await Write(output, new byte[]{5,1,method}).ConfigureAwait(false);
            var selected = await ReadExact(output,2).ConfigureAwait(false);
            if (selected[0] != 5) throw new IOException("上游返回了无效的 SOCKS5 握手");
            if (selected[1] != method) throw new ProxyDenial("auth_required","SOCKS5 代理拒绝认证方式");
            using (var packet = new MemoryStream())
            {
                if (method == 2)
                {
                    var user = Encoding.UTF8.GetBytes(upstream.User); var pass = Encoding.UTF8.GetBytes(upstream.Secret);
                    packet.WriteByte(1); packet.WriteByte((byte)user.Length); packet.Write(user,0,user.Length);
                    packet.WriteByte((byte)pass.Length); packet.Write(pass,0,pass.Length);
                    await Write(output,packet.ToArray()).ConfigureAwait(false);
                    var reply = await ReadExact(output,2).ConfigureAwait(false);
                    if (reply[0] != 1) throw new IOException("SOCKS5 上游返回了无效的认证响应");
                    if (reply[1] != 0) throw new ProxyDenial("auth_required","SOCKS5 上游拒绝用户名或密码");
                    packet.SetLength(0);
                }
                packet.WriteByte(5); packet.WriteByte(1); packet.WriteByte(0);
                string host = target.IdnHost.Trim('[', ']');
                IPAddress ip; byte[] addr;
                if (IPAddress.TryParse(host, out ip))
                {
                    addr = ip.GetAddressBytes(); packet.WriteByte((byte)(addr.Length == 4 ? 1 : 4));
                }
                else
                {
                    addr = Encoding.ASCII.GetBytes(host);
                    if (addr.Length > 253) throw new IOException("目标域名过长");
                    packet.WriteByte(3); packet.WriteByte((byte)addr.Length);
                }
                packet.Write(addr,0,addr.Length); packet.WriteByte((byte)(target.Port >> 8)); packet.WriteByte((byte)target.Port);
                await Write(output,packet.ToArray()).ConfigureAwait(false);
            }
            var result = await ReadExact(output,4).ConfigureAwait(false);
            if (result[0] != 5 || result[2] != 0) throw new IOException("SOCKS5 上游返回了无效的隧道响应");
            if (result[1] != 0) throw new ProxyDenial(result[1]==5?"refused":"unknown","SOCKS5 隧道失败（代码 " + result[1] + "）");
            int size = result[3] == 1 ? 4 : result[3] == 4 ? 16 : result[3] == 3 ? (await ReadExact(output,1).ConfigureAwait(false))[0] : -1;
            if (size < 0) throw new IOException("SOCKS5 代理返回了无效地址");
            await ReadExact(output,size + 2).ConfigureAwait(false);
        }
        sealed class UpstreamTransferException : IOException
        {
            public UpstreamTransferException(string stage, IOException ex) : base("已建立的隧道中断（" + stage + "）",ex) {}
        }
        async Task Pump(NetworkStream source, NetworkStream destination, bool fromUpstream,string observedHost,ArraySegment<byte> pending)
        {
            long bytesSeen=0;
            byte[] bytes = new byte[32768];
            while(true)
            {
                if(pending.Count==0)
                {
                    int read;
                    try { read = await source.ReadAsync(bytes,0,bytes.Length).ConfigureAwait(false); }
                    catch(IOException e) { if(fromUpstream) throw new UpstreamTransferException("读取上游",e); throw; }
                    if(read==0) return;
                    pending = new ArraySegment<byte>(bytes,0,read);
                }
                int n=pending.Count;
                try { await destination.WriteAsync(pending.Array,pending.Offset,n).ConfigureAwait(false); }
                catch(IOException e) { if(!fromUpstream) throw new UpstreamTransferException("写入上游",e); throw; }
                pending=default(ArraySegment<byte>);
                if (fromUpstream) Interlocked.Add(ref downloaded, n);
                else Interlocked.Add(ref uploaded, n);
                if(observedHost!=null && (bytesSeen+=n)>=TrafficThreshold)
                {
                    var notify=LargeTransfer;
                    if(notify!=null) notify(observedHost,fromUpstream,bytesSeen);
                    observedHost=null;
                }
            }
        }
        async Task Serve(TcpClient child)
        {
            var remote = Socket.OSSupportsIPv6 ? new TcpClient(AddressFamily.InterNetworkV6) : new TcpClient();
            if (remote.Client.AddressFamily == AddressFamily.InterNetworkV6) remote.Client.DualMode = true;
            bool established = false;
            bool timeout = false;
            bool socks = false, wantsTunnel = false;
            bool isProbe = false;
            long admittedEpoch=-1;
            Timer deadline = null;
            Generation generation=null;
            try
            {
                lock (gate) { if (stopped) return; owned.Add(remote); }
                // Also close the downstream if a client never finishes its request.
                deadline = new Timer(delegate { lock(gate) { if(established) return; timeout = true; remote.Close(); child.Close(); } },null,15000,Timeout.Infinite);
                child.NoDelay = true;
                remote.NoDelay = true;
                var input = child.GetStream();
                int peer = SocketOwner.ClientProcess(child);
                if (peer <= 0 || !allowClient(peer))
                {
                    await WriteText(input,"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    // A close with unread request bytes may reset TCP before Windows delivers 403.
                    // Send FIN first and briefly drain the rejected client without forwarding it.
                    child.Client.Shutdown(SocketShutdown.Send);
                    deadline.Change(1000,Timeout.Infinite);
                    var discard = new byte[1024];
                    try
                    {
                        for(int n = 0; n < 16; n++)
                            if(await input.ReadAsync(discard,0,discard.Length).ConfigureAwait(false) == 0) break;
                    }
                    catch(IOException) {} catch(ObjectDisposedException) {}
                    return;
                }
                // Identify the account guard's own checks by their Windows socket owner.
                isProbe = peer == probeProcessId;
                if(!isProbe)
                {
                    lock(gate)
                    {
                        if(stopped || clientsPaused) return;
                        admittedEpoch=pauseEpoch;
                        applicationSockets.Add(child);
                        applicationSockets.Add(remote);
                    }
                }
                byte? firstByte = acceptSocks ? (byte?)(await ReadExact(input,1).ConfigureAwait(false))[0] : null;
                socks = firstByte == 5;
                Uri target;
                var clientPayload=default(ArraySegment<byte>);
                var serverPayload=default(ArraySegment<byte>);
                var include=ObserveUntaggedClient;
                bool observed=include!=null && include(peer);
                if (socks) target = await ReadSocksTarget(input).ConfigureAwait(false);
                else
                {
                    var requestHeader=await ReadHeader(input,firstByte).ConfigureAwait(false);
                    string header=requestHeader.Text;
                    clientPayload=requestHeader.Payload;
                    // Only the PID-checked router sets this marker. Protected paths share the same upstream without it.
                    if(LargeTransfer!=null && header.IndexOf("\r\nProxy-Authorization: Basic YnVsazpidWxr\r\n",StringComparison.OrdinalIgnoreCase)>=0)
                        observed=true;
                    string[] request=header.Substring(0,header.IndexOf("\r\n",StringComparison.Ordinal)).Split(' ');
                    target = request.Length == 3 && request[0] == "CONNECT" ? TunnelTarget(request[1]) : null;
                    if (target == null)
                        await WriteText(input,"HTTP/1.1 405 Method Not Allowed\r\nConnection: close\r\nContent-Length: 0\r\n\r\n").ConfigureAwait(false);
                }
                if (target == null) return;
                wantsTunnel = true;
                lock(gate)
                {
                    if(stopped) return;
                    generation=current;
                    generation.Users++;
                }
                Upstream upstream=generation.Route;
                await remote.ConnectAsync(upstream.Host,upstream.Port).ConfigureAwait(false);
                if(upstream.VerifyPeer!=null && !upstream.VerifyPeer(remote))
                    throw new IOException("本机节点内核已退出或监听身份已改变，请重新启动专用会话");
                string authority=target.Host+":"+target.Port.ToString(CultureInfo.InvariantCulture);
                if(upstream.Scheme=="http") serverPayload=await DialHttp(upstream,remote.GetStream(),authority).ConfigureAwait(false);
                else await DialSocks(upstream,remote.GetStream(),target).ConfigureAwait(false);
                var output=remote.GetStream();
                await (socks ? Write(input,SocksReply(0)) : WriteText(input,"HTTP/1.1 200 Connection Established\r\n\r\n")).ConfigureAwait(false);
                lock (gate)
                {
                    if (timeout || stopped) return;
                    established = true; active++; completed++;
                    if (generation == current) { generation.HasConnected = true; unrecovered = false; }
                }
                deadline.Dispose(); deadline = null;
                string observedHost=observed && !isProbe && LargeTransfer!=null?target.IdnHost:null;
                var outbound = Pump(input, output, false,observedHost,clientPayload);
                var inbound = Pump(output, input, true,observedHost,serverPayload);
                var first = await Task.WhenAny(outbound, inbound).ConfigureAwait(false);
                await first.ConfigureAwait(false);
                // Preserve TCP half-close so a trailing response is still delivered.
                try { (first == outbound ? remote : child).Client.Shutdown(SocketShutdown.Send); } catch(SocketException) {}
                await Task.WhenAll(outbound,inbound).ConfigureAwait(false);
            }
            catch(Exception ex)
            {
                lock(gate)
                {
                    if (!stopped && (isProbe || admittedEpoch<0 || admittedEpoch==pauseEpoch) && (generation==null || generation==current) && (!established || ex is UpstreamTransferException))
                    {
                        failed++;
                        if(generation==current)
                        {
                            unrecovered=true;
                            if(!isProbe) clientFailures++;
                        }
                        lastFailure = timeout ? "代理握手超时（15 秒）" : ErrorMessage(ex);
                        var denied=ex as ProxyDenial;
                        var socket=ex as SocketException ?? ex.InnerException as SocketException;
                        lastUpstreamHttp=denied==null?0:denied.Status;
                        lastReason=denied!=null?denied.Reason:
                            timeout || (socket!=null && socket.SocketErrorCode==SocketError.TimedOut)?"timeout":
                            socket!=null && socket.SocketErrorCode==SocketError.ConnectionRefused?"refused":"unknown";
                    }
                }
                if (!established && (!socks || wantsTunnel)) try
                {
                    byte[] error = socks ? SocksReply(1) :
                        Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                    child.GetStream().Write(error, 0, error.Length);
                } catch {}
            }
            finally
            {
                if(deadline != null) deadline.Dispose();
                lock(gate) { if(established) active--; owned.Remove(remote); owned.Remove(child); applicationSockets.Remove(remote); applicationSockets.Remove(child); }
                child.Close(); remote.Close();
                if(generation!=null) Release(generation);
            }
        }
        internal bool TryReplace(Upstream expected, Upstream replacement, Action retire)
        {
            return TryReplaceAll(new[]{new Replacement(this,expected,replacement,retire)},delegate {});
        }

        internal sealed class Replacement
        {
            internal readonly Relay Target;
            internal readonly Upstream Expected, Next;
            internal readonly Action Retire;

            internal Replacement(Relay target, Upstream expected, Upstream next, Action retire)
            { Target=target; Expected=expected; Next=next; Retire=retire; }
        }

        private static readonly object replacementGate = new object();

        // Hold each listener's gate until all are ready and the settings write
        // has succeeded. A rejected batch cannot switch a subset of listeners.
        internal static bool TryReplaceAll(IList<Replacement> changes,Action commit)
        {
            var cleanup = new List<Action>(changes.Count);
            bool applied;
            lock(replacementGate) applied=ReplaceAt(changes,0,commit,cleanup);
            foreach (var retire in cleanup) retire();
            return applied;
        }

        private static bool ReplaceAt(IList<Replacement> changes,int index,Action commit,List<Action> cleanup)
        {
            if(index==changes.Count) { commit(); return true; }
            var change=changes[index];
            var relay=change.Target;
            lock(relay.gate)
            {
                if(relay.stopped || !Object.ReferenceEquals(relay.current.Route,change.Expected) || relay.retiring!=null)
                    return false;
                var next=new Generation { Route=change.Next };
                if(!ReplaceAt(changes,index+1,commit,cleanup)) return false;
                if(relay.current.Users==0) cleanup.Add(change.Retire);
                else { relay.retiring=relay.current; relay.retiring.Retire=change.Retire; }
                relay.current=next; relay.unrecovered=false;
                return true;
            }
        }
        private void Release(Generation generation)
        {
            Action cleanup=null;
            lock(gate)
            {
                generation.Users--;
                if(retiring==generation && generation.Users==0)
                { cleanup=generation.Retire; retiring=null; }
            }
            if(cleanup!=null) cleanup();
        }
        public void Dispose()
        {
            Action cleanup=null;
            lock(gate)
            {
                if(stopped) return;
                stopped = true; listener.Stop();
                foreach(var client in owned) client.Close();
                if(retiring!=null) {cleanup=retiring.Retire;retiring=null;}
            }
            if(cleanup!=null) cleanup();
        }
    }
}
