using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodexLink;

internal static class RelayTests
{
    // Synthetic fixtures only. Both proxy protocols terminate at an in-process
    // TLS echo fixture. The reserved .invalid name is never resolved by Windows.
    private const string Host = "model.fixture.invalid";
    private const string User = "test-user";
    private const string Secret = "fixture:secret@relay";
    private static readonly byte[] Payload = { 0, 255, 42, 13, 10, 0, 128, 129, 32, 7 };
    private static string self, runDir;
    private static int passed;

    private static void Require(bool value, string label) { if (!value) throw new Exception(label); }
    private static void Pass(string label, bool value)
    {
        Require(value, label);
        Console.WriteLine("PASS " + label); passed++;
    }
    private static void Until(Func<bool> ready, string label)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.ElapsedMilliseconds >= 12000) throw new TimeoutException(label);
            Thread.Sleep(15);
        }
    }
    private static string Header(Stream stream)
    {
        var bytes = new List<byte>();
        int tail = 0;
        while (bytes.Count < 16384)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            bytes.Add((byte)b);
            tail = unchecked((tail << 8) | b);
            if (tail == 0x0d0a0d0a) return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new InvalidDataException();
    }
    private static void Send(Stream stream, byte[] bytes) { stream.Write(bytes, 0, bytes.Length); }
    private static void Text(Stream stream, string text) { Send(stream, Encoding.ASCII.GetBytes(text)); }
    private static byte[] Exact(Stream stream, int size)
    {
        var result = new byte[size];
        int pos = 0;
        while(pos != size)
        {
            int n = stream.Read(result, pos, size-pos);
            if (n == 0) throw new EndOfStreamException();
            pos += n;
        }
        return result;
    }
    private static void FixtureWire(Stream stream, string mode, X509Certificate2 cert)
    {
        if (mode.StartsWith("http"))
        {
            string request = Header(stream);
            string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + Secret));
            Require(request.StartsWith("CONNECT " + Host + ":443 HTTP/1.1\r\n",StringComparison.Ordinal) &&
                request.Contains("Proxy-Authorization: Basic " + auth + "\r\n"), "HTTP upstream target and credentials");
            if (mode.StartsWith("http407",StringComparison.Ordinal))
            {
                Text(stream, "HTTP/1.1 407 " + Secret + "\r\nProxy-Authenticate: Basic realm=\"" + User + "\"\r\n\r\n");
                return;
            }
            Text(stream, "HTTP/1.1 200 Established\r\n\r\n");
        }
        else
        {
            bool auth = mode != "socks-none";
            byte method = (byte)(auth ? 2 : 0);
            Require(Exact(stream,3).SequenceEqual(new byte[] {5,1,method}),"SOCKS greeting");
            Send(stream,new byte[]{5,method});
            if (auth)
            {
                Require(stream.ReadByte() == 1, "RFC 1929 version");
                string user = Encoding.UTF8.GetString(Exact(stream,stream.ReadByte()));
                string secret = Encoding.UTF8.GetString(Exact(stream,stream.ReadByte()));
                Require(user == User && secret == Secret, "SOCKS upstream credentials");
                if (mode == "socks-denied") { Send(stream,new byte[]{1,1}); return; }
                Send(stream,new byte[]{1,0});
            }
            Require(Exact(stream,4).SequenceEqual(new byte[]{5,1,0,3}) &&
                Encoding.ASCII.GetString(Exact(stream, stream.ReadByte())) == Host &&
                Exact(stream,2).SequenceEqual(new byte[]{1,187}), "SOCKS remote DNS target and port");
            Send(stream, new byte[]{5,0,0,1,127,0,0,1,0,1});
        }
        using (var tls = new SslStream(stream, true))
        {
            tls.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false);
            byte[] received = Exact(tls, Payload.Length);
            Require(received.SequenceEqual(Payload),"TLS payload at fixture");
            Array.Reverse(received); Send(tls, received);
            // Test coordinator will close the relay with this tunnel still open.
            try { Require(tls.ReadByte() == -1,"upstream released"); } catch(IOException) { }
        }
    }

    private static int Child(string[] args)
    {
        string mode = args[0], directory = args[1];
        bool inside = mode.StartsWith("inside",StringComparison.Ordinal), socks = mode.EndsWith("-socks",StringComparison.Ordinal);
        try
        {
            Uri relay = new Uri(args[2]);
            if (inside)
            {
                Until(() => File.Exists(Path.Combine(directory, "go")), "waiting for independent client");
                string[] names = {"HTTP_PROXY","HTTPS_PROXY","ALL_PROXY"};
                Require(names.All(n => Environment.GetEnvironmentVariable(n) == relay.GetLeftPart(UriPartial.Authority)), "child environment exposes local endpoint only");
            }
            using (var peer = new TcpClient())
            {
                peer.ReceiveTimeout = 8000; peer.SendTimeout = 8000;
                peer.Connect(IPAddress.Loopback, relay.Port);
                var stream = peer.GetStream();
                if (socks) Send(stream,new byte[]{5,1,0});
                if (inside && socks)
                {
                    Require(Exact(stream,2).SequenceEqual(new byte[]{5,0}),"authorized SOCKS5 negotiation");
                    Send(stream,new byte[]{5,1,0,3,(byte)Host.Length});
                    Text(stream,Host);
                    Send(stream,new byte[]{1,187});
                    byte[] reply = Exact(stream,10);
                    Require(reply[0] == 5 && reply[2] == 0 && reply[3] == 1,"valid SOCKS5 result");
                    if (args[4] == "fail") return reply[1] != 0 ? 0 : 1;
                    Require(reply[1] == 0,"owned SOCKS5 connection accepted");
                }
                else
                {
                    if (inside) Text(stream, "CONNECT " + Host + ":443 HTTP/1.1\r\nHost: " + Host + ":443\r\n\r\n");
                    string head = Header(stream);
                    Require(!head.Contains(User) && !head.Contains(Secret),"no credentials in client response");
                    if (!inside) return head.StartsWith("HTTP/1.1 403 ") ? 0 : 1;
                    if (args[4] == "fail") return head.StartsWith("HTTP/1.1 502 ") ? 0 : 1;
                    Require(head.StartsWith("HTTP/1.1 200 "), "owned connection accepted");
                }
                using (var tls = new SslStream(stream, true, (s,c,chain,e) => c != null && c.GetCertHashString() == args[3]))
                {
                    tls.AuthenticateAsClient(Host,null,SslProtocols.Tls12,false);
                    Send(tls, Payload);
                    Require(Exact(tls,Payload.Length).SequenceEqual(Payload.Reverse()), "TLS echo at managed child");
                    File.WriteAllText(Path.Combine(directory,"echo"), "ok");
                    try { Require(tls.ReadByte() == -1,"downstream released"); } catch(IOException) { }
                    File.WriteAllText(Path.Combine(directory,"released"), "ok");
                }
            }
            return 0;
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(directory,mode + ".error"),ex.ToString()); return 1; }
    }

    private static void RunCase(string mode,X509Certificate2 cert)
    {
        bool success = mode == "http" || mode == "http-ipv6" || mode == "socks-auth" || mode == "socks-none" || mode == "http-browser";
        bool socksClient = mode.EndsWith("-browser",StringComparison.Ordinal);
        string directory = Directory.CreateDirectory(Path.Combine(runDir,mode)).FullName;
        var upstream = new TcpListener(mode == "http-ipv6" ? IPAddress.IPv6Loopback : IPAddress.Loopback,0);
        upstream.Start();
        int port = ((IPEndPoint)upstream.LocalEndpoint).Port;
        Task serve = null;
        try
        {
            if (mode == "refused") upstream.Stop();
            else serve = Task.Run(delegate {
                using (var peer = upstream.AcceptTcpClient())
                {
                    peer.ReceiveTimeout = 10000; peer.SendTimeout = 8000;
                    FixtureWire(peer.GetStream(), mode, cert);
                }
            });
            string scheme = mode.StartsWith("socks") ? "socks5" : "http";
            string login = mode == "socks-none" ? "" : User + ":" + Uri.EscapeDataString(Secret) + "@";
            Upstream route = Upstream.Parse(scheme + "://" + login + (mode == "http-ipv6" ? "[::1]:" : "127.0.0.1:") + port);
            Require(!route.Label.Contains(User) && !route.Label.Contains(Secret), "display label hides credentials");
            Func<Uri,ManagedSession> start = delegate(Uri endpoint)
            {
                var variables = new StringDictionary();
                Route.ApplyEnvironment(variables,endpoint);
                var env = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in variables.Keys) env[key] = variables[key];
                return ManagedSession.Start(self,(socksClient ? "inside-socks" : "inside") + " \"" + directory + "\" " + endpoint + " " + cert.Thumbprint + " " +
                    (success ? "ok" : "fail"),directory,env,true);
            };
            using (var session = socksClient ? RoutedSession.StartBrowser(route,start) : RoutedSession.Start(route,start))
            {
                Uri endpoint = session.Relay.Endpoint;
                using (var outside = Process.Start(new ProcessStartInfo(self,(socksClient ? "outside-socks" : "outside") + " \"" + directory + "\" " + endpoint)
                { UseShellExecute = false, CreateNoWindow = true }))
                {
                    Require(outside.WaitForExit(10000) && outside.ExitCode == 0,"external fixture expected HTTP 403");
                }
                Require(!upstream.Server.IsBound || !upstream.Pending(), "unauthorized client not forwarded");
                Require(!session.Relay.HasVerifiedConnection,"a bound relay and unauthorized request are insufficient to establish route health");
                Pass(mode + " external same-image process rejected with 403", true);
                File.WriteAllText(Path.Combine(directory, "go"),"ok");
                int active,established,failures; string latest;
                if (success)
                {
                    Until(() => File.Exists(Path.Combine(directory,"echo")) || !session.Job.IsRunning,"managed TLS echo");
                    session.Relay.Snapshot(out active,out established,out failures,out latest);
                    Pass(mode + " managed process exchanges binary TLS payload through authenticated fixture", File.Exists(Path.Combine(directory,"echo")) &&
                        active == 1 && established == 1 && failures == 0 && session.Relay.HasVerifiedConnection);
                    var closeTime = Stopwatch.StartNew();
                    session.Relay.Dispose();
                    Require(!session.Relay.HasVerifiedConnection,"closing the listener clears previous connection proof");
                    Until(() => !session.Job.IsRunning,"downstream released after disposal");
                    Require(serve.Wait(6000),"upstream released after disposal");
                    Until(delegate {
                        session.Relay.Snapshot(out active,out established,out failures,out latest); return active == 0;
                    },"active tunnel count returns to zero");
                    bool listenerClosed = false;
                    using (var check = new TcpClient()) try { check.Connect(IPAddress.Loopback,endpoint.Port); }
                    catch(SocketException ex) { listenerClosed = ex.SocketErrorCode == SocketError.ConnectionRefused; }
                    Pass(mode + " both socket ends and listener released on disposal",
                        session.Job.RootExitCode == 0 && listenerClosed && File.Exists(Path.Combine(directory,"released")) &&
                        closeTime.ElapsedMilliseconds < 5000);
                }
                else
                {
                    Until(() => !session.Job.IsRunning, "negative case did not complete");
                    if (serve != null) Require(serve.Wait(6000),"fixture did not finish");
                    session.Relay.Snapshot(out active,out established,out failures,out latest);
                    string expected = mode.StartsWith("http407",StringComparison.Ordinal) ? "407" : mode == "socks-denied" ? "用户名或密码" : "ConnectionRefused";
                    Pass(mode + " proxy failure reply issued; failure classified; credentials absent from feedback", active == 0 && established == 0 &&
                        failures == 1 && !session.Relay.HasVerifiedConnection && session.Job.RootExitCode == 0 &&
                        latest.Contains(expected) && !latest.Contains(User) && !latest.Contains(Secret));
                }
            }
        }
        finally { upstream.Stop(); }
    }

    private static void ClientFailureClassification()
    {
        var upstream=new TcpListener(IPAddress.Loopback,0);
        upstream.Start();
        try
        {
            int guard;
            using(var process=Process.GetCurrentProcess()) guard=process.Id;
            int port=((IPEndPoint)upstream.LocalEndpoint).Port;
            int browser=0;
            using(var relay=new Relay(Upstream.Parse("http://127.0.0.1:"+port),
                id=>id==guard || id==Volatile.Read(ref browser),true,0,guard))
            {
                var serve=Task.Run(()=>
                {
                    for(int i=0;i<2;i++)
                    using(var peer=upstream.AcceptTcpClient())
                    {
                        peer.ReceiveTimeout=5000;
                        var stream=peer.GetStream();
                        Require(Header(stream).StartsWith("CONNECT "+Host+":443 "), "loopback fixture target");
                        Text(stream,"HTTP/1.1 502 Fixture\r\nContent-Length: 0\r\n\r\n");
                    }
                });
                using(var probe=new TcpClient())
                {
                    probe.ReceiveTimeout=5000;
                    probe.Connect(IPAddress.Loopback,relay.Endpoint.Port);
                    Text(probe.GetStream(),"CONNECT "+Host+":443 HTTP/1.1\r\n\r\n");
                    Require(Header(probe.GetStream()).StartsWith("HTTP/1.1 502 "), "guard receives its actual proxy failure");
                }
                Pass("guard probe failures do not signal a browser client fault",relay.HasUnrecoveredFailure && relay.ClientFailureCount==0);

                var directory=Directory.CreateDirectory(Path.Combine(runDir,"client-failure")).FullName;
                var variables=new StringDictionary();
                Route.ApplyEnvironment(variables,relay.Endpoint);
                var env=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach(string key in variables.Keys) env[key]=variables[key];
                using(var child=ManagedSession.Start(self,"inside \""+directory+"\" "+relay.Endpoint+" unused fail",directory,env,true))
                {
                    Volatile.Write(ref browser,child.RootProcessId);
                    File.WriteAllText(Path.Combine(directory,"go"),"ok");
                    Until(()=>!child.IsRunning,"client failure fixture exits");
                    Pass("a separate permitted browser process still signals its failed tunnel",child.RootExitCode==0 &&
                        serve.Wait(5000) && relay.ClientFailureCount==1);
                }
            }
        }
        finally { upstream.Stop(); }
    }

    private static void BufferedHandshake()
    {
        var upstream=new TcpListener(IPAddress.Loopback,0);
        upstream.Start();
        try
        {
            int port=((IPEndPoint)upstream.LocalEndpoint).Port;
            int owner=Process.GetCurrentProcess().Id;
            var greeting=Payload.Reverse().ToArray();
            using(var relay=new Relay(Upstream.Parse("http://127.0.0.1:"+port),id=>id==owner,true))
            {
                var server=Task.Run(delegate {
                    using(var peer=upstream.AcceptTcpClient())
                    {
                        peer.ReceiveTimeout=6000;
                        var wire=peer.GetStream();Header(wire);
                        Send(wire,Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n").Concat(greeting).ToArray());
                        Require(Exact(wire,Payload.Length).SequenceEqual(Payload),"client bytes delivered unchanged and in order");
                        peer.Client.Shutdown(SocketShutdown.Send);
                    }
                });
                using(var client=new TcpClient())
                {
                    client.ReceiveTimeout=6000;client.Connect(IPAddress.Loopback,relay.Endpoint.Port);
                    var wire=client.GetStream();
                    string beginning="CONNECT "+Host+":443 HTTP/1.1\r\nX-Padding: ";
                    string head=beginning+new string('a',16383-beginning.Length-4)+"\r\n\r\n";
                    Text(wire,head.Substring(0,head.Length-2));
                    Send(wire,Encoding.ASCII.GetBytes(head.Substring(head.Length-2)).Concat(Payload).ToArray());
                    Require(Header(wire).Contains(" 200 ") && Exact(wire,greeting.Length).SequenceEqual(greeting),"upstream greeting survives CONNECT");
                }
                server.GetAwaiter().GetResult();
                Until(()=>relay.UploadedBytes==Payload.Length && relay.DownloadedBytes==greeting.Length,"payload counters");
                Pass("both ends retain coalesced tunnel bytes, a split terminator and traffic accounting",true);

                using(var rejected=new TcpClient())
                {
                    rejected.ReceiveTimeout=5000;rejected.Connect(IPAddress.Loopback,relay.Endpoint.Port);
                    Text(rejected.GetStream(),"CONNECT "+Host+":443 HTTP/1.1\r\nX: "+new string('a',16384)+"\r\n\r\n");
                    try { rejected.GetStream().ReadByte(); } catch(IOException) {}
                    int active,opened,failed;string reason;
                    relay.Snapshot(out active,out opened,out failed,out reason);
                    Pass("an oversized handshake is rejected before opening an upstream connection",!upstream.Pending() && opened==1 && failed>0);
                }
            }
        }
        finally {upstream.Stop();}
    }
    private static void ResetChecks()
    {
        var upstream = new TcpListener(IPAddress.Loopback,0);
        upstream.Start();
        try
        {
            int port = ((IPEndPoint)upstream.LocalEndpoint).Port;
            int pid; using(var selfProcess = Process.GetCurrentProcess()) pid = selfProcess.Id;
            using(var relay = new Relay(Upstream.Parse("http://127.0.0.1:" + port), id => id == pid))
            {
                for(int retry = 0; retry < 5; retry++)
                {
                    var server = Task.Run(delegate
                    {
                        using(var peer = upstream.AcceptTcpClient())
                        {
                            peer.ReceiveTimeout = 7000;
                            var stream = peer.GetStream(); Header(stream);
                            Text(stream,"HTTP/1.1 200 Tunnel\r\n\r\n");
                            Require(stream.ReadByte() == 42,"wait until downstream received tunnel acknowledgment");
                            peer.Client.LingerState = new LingerOption(true,0);
                            peer.Client.Close(0);
                        }
                    });
                    using(var child = new TcpClient())
                    {
                        child.Connect(IPAddress.Loopback,relay.Endpoint.Port);
                        child.ReceiveTimeout = 7000;
                        Text(child.GetStream(),"CONNECT reset.fixture.invalid:443 HTTP/1.1\r\n\r\n");
                        Require(Header(child.GetStream()).Contains(" 200 "),"tunnel established before reset");
                        child.GetStream().WriteByte(42);
                        Require(server.Wait(7000),"upstream reset fixture");
                        int expected = retry + 1;
                        Until(delegate { int active,total,failed; string detail;
                            relay.Snapshot(out active,out total,out failed,out detail);
                            return failed == expected && total == expected && !relay.HasVerifiedConnection && detail.Contains("读取上游");
                        },"reset after CONNECT should be visible in failure count");
                    }
                }
                Pass("five established tunnels then five upstream resets recorded with transfer stage",true);
            }
        }
        finally { upstream.Stop(); }
    }
    private static int Main(string[] args)
    {
        if (args.Length > 1) return Child(args);
        self = Assembly.GetExecutingAssembly().Location;
        runDir = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(args[0]),"relay " + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using (RSA key = RSA.Create(2048))
            {
                var csr = new CertificateRequest("CN=" + Host,key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
                using (var temp = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1)))
                using (var cert = new X509Certificate2(temp.Export(X509ContentType.Pfx)))
                    foreach (string mode in new[] {"http","http-ipv6","socks-auth","socks-none","http407","socks-denied","refused","http-browser","http407-browser"}) RunCase(mode,cert);
            }
            BufferedHandshake();
            ResetChecks();
            ClientFailureClassification();
            Console.WriteLine(passed + " assertions groups passed"); return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            foreach(string failure in Directory.GetFiles(runDir,"*.error",SearchOption.AllDirectories))
                Console.Error.WriteLine(File.ReadAllText(failure));
            return 1;
        }
    }
}
