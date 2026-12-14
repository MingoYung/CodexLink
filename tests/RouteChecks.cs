using System;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodexLink;

internal static class RouteChecks
{
    private static readonly Uri Target = new Uri("https://fixture.invalid/backend-api/codex/models");
    private static int passed;

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
        passed++;
    }

    private static void Send(Stream stream, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string Headers(Stream stream)
    {
        var text = new StringBuilder();
        for (int i = 0; i < 4096; i++)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            text.Append((char) b);
            if (text.Length >= 4 && text.ToString(text.Length - 4, 4) == "\r\n\r\n")
                return text.ToString();
        }
        throw new InvalidDataException();
    }

    private static RouteResult Against(Action<Stream> serve, int timeout,
        CancellationToken token, RemoteCertificateValidationCallback pin)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            int port = ((IPEndPoint)server.LocalEndpoint).Port;
            Task exchange = Task.Run(() => {
                using (TcpClient connection = server.AcceptTcpClient())
                using (var stream = connection.GetStream())
                {
                    string connect = Headers(stream);
                    if (!connect.StartsWith("CONNECT fixture.invalid:443 HTTP/1.1\r\n"))
                        throw new InvalidDataException("Wrong CONNECT target");
                    serve(stream);
                }
            });
            RouteResult result = Route.ProbeFixtureAsync(new Uri("http://127.0.0.1:" + port),
                Target, timeout, token, pin).GetAwaiter().GetResult();
            if (!exchange.Wait(5000)) throw new TimeoutException("Fixture hung.");
            return result;
        }
        finally { server.Stop(); }
    }

    private static Action<Stream> Respond(X509Certificate2 cert, int status, bool tlsFailure)
    {
        return stream => {
            Send(stream, "HTTP/1.1 200 OK\r\n\r\n");
            using (var tls = new SslStream(stream, true))
            {
                try { tls.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false); }
                catch (AuthenticationException) { if (tlsFailure) return; throw; }
                catch (IOException) { if (tlsFailure) return; throw; }
                if (tlsFailure) return;
                string request = Headers(tls);
                if (!request.StartsWith("GET /backend-api/codex/models HTTP/1.1\r\n")
                    || request.IndexOf("Authorization:", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidDataException("Unexpected service request.");
                Send(tls, "HTTP/1.1 " + status + " Fixture\r\nContent-Length: 0\r\n\r\n");
            }
        };
    }

    public static int Main()
    {
        try
        {
            Uri proxy;
            string error;
            Check(!Route.TryParse("http://user:secret@127.0.0.1:1234", out proxy, out error)
                && !error.Contains("secret"), "relay credential rejection and redaction");
            Check(!Route.TryParse("http://192.0.2.1:1234", out proxy, out error), "non-loopback relay rejection");
            Check(Route.TryParse("http://127.0.0.1:1234", out proxy, out error), "valid loopback relay");
            var env = new StringDictionary { { "NO_PROXY", "*" }, { "OTHER", "same" } };
            Route.ApplyEnvironment(env, proxy);
            Check(env["HTTPS_PROXY"] == "http://127.0.0.1:1234" && env["NO_PROXY"] != "*"
                && env["OTHER"] == "same" && Route.ElectronProxyArgument(proxy) == "--proxy-server=http://127.0.0.1:1234",
                "scoped child environment and Chromium argument");
            using (RSA key = RSA.Create(2048))
            {
                var csr = new CertificateRequest("CN=fixture.invalid", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var issued = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
                // Schannel needs a CAPI/CNG key handle. DefaultKeySet releases the temporary
                // key with this object. No certificate or trust anchor is added to a store.
                using (var cert = new X509Certificate2(issued.Export(X509ContentType.Pfx)))
                {
                    RemoteCertificateValidationCallback fixturePin = (s, c, chain, err) => c.GetCertHashString() == cert.Thumbprint;
                    foreach (int code in new[] { 200, 204, 401, 403, 429, 503 })
                    {
                        RouteResult result = Against(Respond(cert, code, false), 4000, CancellationToken.None, fixturePin);
                        Check(result.Stage == "service" && result.StatusCode == code
                            && result.Success == (code == 200 || code == 204 || code == 401), "TLS service status " + code);
                        Check(result.ProxyMs>=0 && result.TlsMs>=0 && result.ServiceMs>=0 &&
                            result.ProxyMs+result.TlsMs+result.ServiceMs==result.ElapsedMs,"timing accounts for each stage " + code);
                    }
                    RouteResult invalid = Against(Respond(cert, 200, true), 4000, CancellationToken.None, null);
                    Check(!invalid.Success && invalid.Stage == "tls", "untrusted TLS rejected by default");
                    Check(invalid.ServiceMs<0 && invalid.ProxyMs+invalid.TlsMs==invalid.ElapsedMs,"TLS failure has no service sample");
                }
            }
            foreach (int code in new[] { 407, 502, 504 })
            {
                RouteResult result = Against(s => Send(s, "HTTP/1.1 " + code + " Fixture\r\n\r\n"),
                    4000, CancellationToken.None, null);
                Check(!result.Success && result.Stage == "tunnel" && result.StatusCode == code, "CONNECT status " + code);
            }
            RouteResult timeout = Against(s => Thread.Sleep(350), 150, CancellationToken.None, null);
            Check(!timeout.Success && timeout.Stage == "tunnel" && timeout.ElapsedMs < 1500, "end-to-end deadline");
            Check(timeout.ProxyMs==timeout.ElapsedMs && timeout.TlsMs<0 && timeout.ServiceMs<0,"CONNECT timeout has no TLS or service sample");
            using (var cancel = new CancellationTokenSource())
            {
                RouteResult cancelled = Against(s => { cancel.Cancel(); Thread.Sleep(50); }, 4000, cancel.Token, null);
                Check(!cancelled.Success && cancelled.Stage == "cancelled", "in-flight cancellation");
            }
            Console.WriteLine("Total " + passed);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
