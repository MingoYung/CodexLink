using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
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
    internal enum CallbackResult
    {
        Delivered=0, Invalid=2, NoSession=3, LineUnavailable=4, WindowUnavailable=5, HandlerUnavailable=6
    }

    internal sealed class AntigravityCallback : IDisposable
    {
        const int maxLength = 12288;
        static readonly string prefix = AntigravityProtocol.Scheme + "://oauth-success";
        static readonly string pipeName = PipeName();
        readonly NamedPipeServerStream pipe;
        readonly CancellationTokenSource stop = new CancellationTokenSource();

        static string PipeName()
        {
            using(var user = WindowsIdentity.GetCurrent())
            using(var self = Process.GetCurrentProcess())
            using(var hash = SHA256.Create())
                return "CodexLink.Antigravity." + user.User.Value + "." + self.SessionId + "." +
                    BitConverter.ToString(hash.ComputeHash(Encoding.Unicode.GetBytes(AntigravityProtocol.HelperImage.ToUpperInvariant()))).Replace("-","").Substring(0,24);
        }

        internal static bool Allowed(string address)
        {
            if (String.IsNullOrEmpty(address) || address.Length > maxLength ||
                !address.StartsWith(prefix,StringComparison.Ordinal) ||
                (address.Length != prefix.Length && "/?#".IndexOf(address[prefix.Length]) < 0) ||
                address.Any(c => c < '!' || c > '~' || c == '"' || c == '\\')) return false;
            Uri uri;
            return Uri.TryCreate(address,UriKind.Absolute,out uri) && uri.Host == "oauth-success" &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/";
        }

        internal static CallbackResult Send(string address)
        {
            if (!Allowed(address)) return CallbackResult.Invalid;
            try { return SendAsync(address).GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                if (!ExpectedPipeFailure(error)) throw;
                return CallbackResult.NoSession;
            }
        }

        static async Task<CallbackResult> SendAsync(string address)
        {
            using(var client = new NamedPipeClientStream(".",pipeName,PipeDirection.InOut,PipeOptions.Asynchronous))
            using(var timeout = new CancellationTokenSource(8500))
            using(timeout.Token.Register(client.Dispose))
            {
                client.Connect(600);
                uint pid;
                if (!GetNamedPipeServerProcessId(client.SafePipeHandle,out pid) || !IsHelperPeer(pid))
                    return CallbackResult.HandlerUnavailable;
                byte[] body = Encoding.ASCII.GetBytes(address);
                byte[] header = BitConverter.GetBytes(body.Length);
                await client.WriteAsync(header,0,header.Length,timeout.Token).ConfigureAwait(false);
                await client.WriteAsync(body,0,body.Length,timeout.Token).ConfigureAwait(false);
                var reply = new byte[1];
                if (!await Read(client,reply,timeout.Token).ConfigureAwait(false)) return CallbackResult.NoSession;
                await client.WriteAsync(new byte[]{1},0,1,timeout.Token).ConfigureAwait(false);
                return Enum.IsDefined(typeof(CallbackResult),(int)reply[0]) ? (CallbackResult)reply[0] : CallbackResult.HandlerUnavailable;
            }
        }

        internal AntigravityCallback(Func<string,CancellationToken,Task<CallbackResult>> forward)
        {
            var acl = new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
            using (var identity = WindowsIdentity.GetCurrent())
                acl.AddAccessRule(new PipeAccessRule(identity.User,PipeAccessRights.FullControl,AccessControlType.Allow));
            pipe = new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,512,512,acl);
            var token = stop.Token;
            var listening = Task.Run(() => Listen(forward,token));
            listening.ContinueWith(task => stop.Dispose(),TaskScheduler.Default);
        }

        async Task Listen(Func<string,CancellationToken,Task<CallbackResult>> forward, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    uint pid;
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid) || !IsHelperPeer(pid)) continue;
                    using(var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        limit.CancelAfter(7800);
                        string address = await ReadAddress(pipe,limit.Token).ConfigureAwait(false);
                        var result = Allowed(address) ? await forward(address,limit.Token).ConfigureAwait(false) : CallbackResult.Invalid;
                        var response = new[]{ (byte)result };
                        await pipe.WriteAsync(response,0,response.Length,limit.Token).ConfigureAwait(false);
                        // Wait for the reader to receive the result before reusing the pipe.
                        await Read(pipe,new byte[1],limit.Token).ConfigureAwait(false);
                    }
                }
                catch(Exception error) { if (!ExpectedPipeFailure(error)) throw; }
                finally
                {
                    try { if (pipe.IsConnected) pipe.Disconnect(); }
                    catch(Exception error) { if (!ExpectedPipeFailure(error)) throw; }
                }
            }
        }

        static async Task<string> ReadAddress(Stream stream, CancellationToken token)
        {
            var head = new byte[4];
            if (!await Read(stream,head,token).ConfigureAwait(false)) return null;
            int size = BitConverter.ToInt32(head,0);
            if (size < prefix.Length || size > maxLength) return null;
            var bytes = new byte[size];
            if (!await Read(stream,bytes,token).ConfigureAwait(false) || bytes.Any(b => b > 127)) return null;
            return Encoding.ASCII.GetString(bytes);
        }

        static async Task<bool> Read(Stream stream, byte[] bytes, CancellationToken token)
        {
            int offset=0;
            while (offset < bytes.Length)
            {
                int received=await stream.ReadAsync(bytes,offset,bytes.Length-offset,token).ConfigureAwait(false);
                if (received == 0) return false;
                offset += received;
            }
            return true;
        }

        static bool IsHelperPeer(uint pid)
        {
            try
            {
                using(var peer = Process.GetProcessById((int)pid))
                using(var self = Process.GetCurrentProcess())
                    return peer.SessionId == self.SessionId && !peer.HasExited &&
                        String.Equals(peer.MainModule.FileName,AntigravityProtocol.HelperImage,StringComparison.OrdinalIgnoreCase);
            }
            catch(Exception error)
            {
                if (!(error is ArgumentException || error is System.ComponentModel.Win32Exception || error is InvalidOperationException)) throw;
                return false;
            }
        }

        static bool ExpectedPipeFailure(Exception error)
        {
            return error is IOException || error is TimeoutException || error is OperationCanceledException ||
                error is InvalidOperationException || error is UnauthorizedAccessException;
        }

        public void Dispose()
        {
            try { stop.Cancel(); } catch(ObjectDisposedException) { }
            pipe.Dispose();
        }

        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);
    }
}
