using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    public sealed class RouteResult
    {
        public bool Success { get; private set; }
        public string Stage { get; private set; }
        public string Detail { get; private set; }
        public int StatusCode { get; private set; }
        public long ElapsedMs { get; private set; }
        internal long ProxyMs {get; private set;}
        internal long TlsMs {get; private set;}
        internal long ServiceMs {get; private set;}
        internal static string Duration(long ms)
        { return ms<1000 ? ms+" ms" : (ms/1000.0).ToString("0.00",CultureInfo.InvariantCulture)+" 秒"; }
        internal string Timing
        {
            get
            {
                var stages=new List<string>();
                if(ProxyMs>=0) stages.Add("接入代理 "+Duration(ProxyMs));
                if(TlsMs>=0) stages.Add("建立加密连接 "+Duration(TlsMs));
                if(ServiceMs>=0) stages.Add("等待响应 "+Duration(ServiceMs));
                return String.Join(" · ",stages);
            }
        }
        internal bool TimedOut { get; private set; }

        internal RouteResult(bool success, string stage, string detail, int statusCode, Stopwatch clock,
            bool timedOut=false,long proxyEnd=-1,long tlsEnd=-1)
        {
            Success = success;
            Stage = stage;
            Detail = detail;
            StatusCode = statusCode;
            ElapsedMs = clock.ElapsedMilliseconds;
            ProxyMs=proxyEnd>=0 ? proxyEnd : ElapsedMs;
            TlsMs=proxyEnd<0 ? -1 : (tlsEnd>=0 ? tlsEnd : ElapsedMs)-proxyEnd;
            ServiceMs=tlsEnd<0 ? -1 : ElapsedMs-tlsEnd;
            TimedOut = timedOut;
        }
    }

    public static class Route
    {
        private static readonly Uri Catalog = new Uri("https://chatgpt.com/backend-api/codex/models");
        private static readonly Uri AntigravityEndpoint = new Uri("https://antigravity.google/");
        private const int ProbeTimeoutMs = 12000;

        // This address belongs to our relay, never to a credential-bearing upstream.
        public static bool TryParse(string value, out Uri proxy, out string error)
        {
            Uri candidate;
            IPAddress address;
            if (Uri.TryCreate(value, UriKind.Absolute, out candidate)
                && candidate.Scheme == Uri.UriSchemeHttp
                && candidate.UserInfo.Length == 0 && candidate.AbsolutePath == "/"
                && candidate.Query.Length == 0 && candidate.Fragment.Length == 0
                && candidate.Port > 0 && candidate.Port <= 65535
                && IPAddress.TryParse(candidate.Host.Trim('[', ']'), out address)
                && IPAddress.IsLoopback(address))
            {
                proxy = candidate;
                error = "";
                return true;
            }
            proxy = null;
            error = "本地转发地址无效。请重新准备连接。";
            return false;
        }

        private static string RequireEndpoint(Uri proxy)
        {
            Uri valid;
            string error;
            if (!TryParse(proxy == null ? null : proxy.OriginalString, out valid, out error))
                throw new ArgumentException(error, "proxy");
            return valid.GetLeftPart(UriPartial.Authority);
        }

        public static string ElectronProxyArgument(Uri proxy)
        {
            return "--proxy-server=" + RequireEndpoint(proxy);
        }

        public static void ApplyEnvironment(StringDictionary environment, Uri proxy)
        {
            string value = RequireEndpoint(proxy);
            environment["HTTP_PROXY"] = value;
            environment["HTTPS_PROXY"] = value;
            environment["ALL_PROXY"] = value;
            environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
            environment["NODE_USE_ENV_PROXY"] = "1";
        }

        // Both desktop app-server and CLI use this home and the account signed in there.
        // Null overrides remove inherited variables in ManagedSession.BuildEnvironment.
        internal static Action<Dictionary<string,string>> ConfigurePublicDownloads {get;set;}
        internal static Dictionary<string,string> CodexEnvironment(Uri proxy,string home)
        {
            var changes=BrowserEnvironment(proxy);
            changes["CODEX_HOME"]=home;
            changes["CODEXLINK_EXE"]=typeof(Route).Assembly.Location;
            var downloads=ConfigurePublicDownloads;
            if(downloads!=null) downloads(changes);
            return changes;
        }

        internal static Dictionary<string,string> BrowserEnvironment(Uri proxy)
        {
            var routes = new StringDictionary();
            ApplyEnvironment(routes, proxy);
            var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in routes.Keys) changes[key] = routes[key];
            changes["CODEX_HOME"] = null;
            changes["CODEX_SQLITE_HOME"] = null;
            changes["OPENAI_API_KEY"] = null;
            changes["CODEX_API_KEY"] = null;
            changes["CODEX_ACCESS_TOKEN"] = null;
            changes["OPENAI_FEDERATION_RULE_ID"] = null;
            changes["OPENAI_IDENTITY_TOKEN_FILE"] = null;
            changes["OPENAI_WORKLOAD_IDENTITY_CONTEXT"] = null;
            changes["ELECTRON_RUN_AS_NODE"] = null;
            return changes;
        }

        public static Task<RouteResult> ProbeAsync(Uri proxy, CancellationToken token)
        {
            RequireEndpoint(proxy);
            return Task.Run(() => Probe(proxy, Catalog, ProbeTimeoutMs, token, null));
        }

        internal static async Task<bool> CheckAntigravityAsync(Uri proxy, CancellationToken token)
        {
            RequireEndpoint(proxy);
            var result = await Task.Run(() => Probe(proxy,AntigravityEndpoint,4500,token,null)).ConfigureAwait(false);
            // An anonymous HTTP status from the authenticated TLS endpoint proves the live route.
            return !token.IsCancellationRequested && result.Stage == "service" && result.StatusCode >= 200;
        }

        internal static Task<RouteResult> ProbeChromeAsync(Uri proxy, Uri target,CancellationToken token,int budgetMs=4000)
        {
            RequireEndpoint(proxy);
            return Task.Run(() => Probe(proxy,target,budgetMs,token,null));
        }

#if ROUTE_TESTS
        // A separate test build pins the ephemeral TLS fixture. Production uses Windows trust.
        internal static Task<RouteResult> ProbeFixtureAsync(Uri proxy, Uri target, int timeoutMs,
            CancellationToken token, RemoteCertificateValidationCallback fixturePin)
        {
            RequireEndpoint(proxy);
            return Task.Run(() => Probe(proxy, target, timeoutMs, token, fixturePin));
        }
#endif

        private static RouteResult Probe(Uri proxy, Uri target, int timeoutMs,
            CancellationToken token, RemoteCertificateValidationCallback fixturePin)
        {
            Stopwatch clock = Stopwatch.StartNew();
            long proxyEnd=-1,tlsEnd=-1;
            string stage = "local";
            IPAddress relayAddress = IPAddress.Parse(proxy.Host.Trim('[', ']'));
            using (TcpClient socket = new TcpClient(relayAddress.AddressFamily))
            using (CancellationTokenSource timeout = new CancellationTokenSource(timeoutMs))
            using (CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token))
            using (stop.Token.Register(socket.Close))
            {
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    socket.Connect(relayAddress, proxy.Port);
                    stage = "tunnel";
                    using (NetworkStream wire = socket.GetStream())
                    {
                        string authority = target.IdnHost + ":" + target.Port.ToString(CultureInfo.InvariantCulture);
                        WriteAscii(wire, "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n");
                        int connectStatus = ReadStatus(wire);
                        if (connectStatus < 200 || connectStatus > 299)
                            return new RouteResult(false, stage, TunnelMessage(connectStatus), connectStatus, clock);

                        proxyEnd=clock.ElapsedMilliseconds;
                        stage = "tls";
                        using (SslStream tls = new SslStream(wire, false, fixturePin))
                        {
                            tls.AuthenticateAsClient(target.IdnHost, null, SslProtocols.Tls12, false);
                            tlsEnd=clock.ElapsedMilliseconds;
                            stage = "service";
                            WriteAscii(tls, "GET " + target.PathAndQuery + " HTTP/1.1\r\nHost: " + target.Authority
                                + "\r\nAccept: application/json\r\nConnection: close\r\n\r\n");
                            int status = ReadStatus(tls);
                            bool reachable = status == 401 || (status >= 200 && status < 300);
                            return new RouteResult(reachable, stage, ServiceMessage(status), status, clock,false,proxyEnd,tlsEnd);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        return new RouteResult(false, "cancelled", "已取消检测。", 0, clock,false,proxyEnd,tlsEnd);
                    if (timeout.IsCancellationRequested)
                        return new RouteResult(false, stage, StageName(stage) + "超时，请检查出口后重试。", 0, clock,true,proxyEnd,tlsEnd);
                    if (!(ex is IOException || ex is SocketException || ex is AuthenticationException
                        || ex is ObjectDisposedException || ex is InvalidOperationException))
                        throw;
                    return new RouteResult(false, stage, FailureMessage(stage, ex), 0, clock,false,proxyEnd,tlsEnd);
                }
            }
        }

        private static void WriteAscii(Stream stream, string request)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(request);
            stream.Write(bytes, 0, bytes.Length);
        }

        // Read exactly to the header boundary so TLS records are left in the tunnel.
        private static int ReadStatus(Stream stream)
        {
            int remaining = 16384;
            string first = ReadLine(stream, ref remaining);
            string[] parts = first.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
            int status;
            if (parts.Length < 2 || !(parts[0] == "HTTP/1.1" || parts[0] == "HTTP/1.0")
                || parts[1].Length != 3 || !int.TryParse(parts[1], NumberStyles.None,
                    CultureInfo.InvariantCulture, out status) || status < 100 || status > 599)
                throw new IOException("Invalid HTTP status.");
            while (ReadLine(stream, ref remaining).Length != 0) { }
            return status;
        }

        private static string ReadLine(Stream stream, ref int remaining)
        {
            StringBuilder line = new StringBuilder();
            while (--remaining >= 0)
            {
                int b = stream.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                if (b == '\n') return line.ToString().TrimEnd('\r');
                line.Append((char)b);
            }
            throw new IOException("HTTP headers exceed limit.");
        }

        private static string StageName(string stage)
        {
            switch (stage)
            {
                case "local": return "连接本地转发";
                case "tunnel": return "建立出口隧道";
                case "tls": return "与服务建立 TLS 连接";
                default: return "等待服务响应";
            }
        }

        private static string FailureMessage(string stage, Exception ex)
        {
            switch (stage)
            {
                case "local": return "本地转发未能接入，请重新准备连接。";
                case "tunnel": return "出口隧道未建立，请检查代理协议、地址和端口。";
                case "tls": return ex is AuthenticationException
                    ? "TLS 握手未通过，请检查系统时间、证书信任和出口配置。"
                    : "TLS 握手期间连接中断，请重试或检查出口。";
                default: return "服务响应不完整或格式有误，请重试。";
            }
        }

        private static string TunnelMessage(int status)
        {
            if (status == 407) return "上游代理要求认证（407），请检查代理账号和密码。";
            if (status == 504) return "上游连接超时（504），请检查代理出口后重试。";
            if (status == 502) return "上游连接失败（502），请检查代理地址、端口和凭据。";
            return "代理拒绝建立隧道（HTTP " + status + "），请检查出口规则和认证设置。";
        }

        private static string ServiceMessage(int status)
        {
            if (status == 401) return "服务已响应（401），匿名检测已到达登录边界。";
            if (status >= 200 && status < 300) return "服务已响应（HTTP " + status + "）。";
            if (status == 403) return "服务拒绝匿名检测（403），需在 Codex 中登录验证。";
            if (status == 429) return "服务限制了请求频率（429），请稍后重试。";
            if (status >= 500) return "服务暂时出错（HTTP " + status + "），请稍后重试。";
            return "服务返回 HTTP " + status + "，尚未确认此入口可用。";
        }
    }
}
