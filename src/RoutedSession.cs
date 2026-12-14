using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    // Publish the Job reference and start its process under the same lock.
    // A fast child making its first CONNECT cannot outrun the membership check.
    internal sealed class RoutedSession : IDisposable
    {
        readonly object gate = new object();
        public Relay Relay { get; private set; }
        public ManagedSession Job { get; private set; }

        public static RoutedSession Start(Upstream upstream, Func<Uri,ManagedSession> start)
        {
            return StartOwned(upstream,start,false);
        }

        internal static RoutedSession StartBrowser(Upstream upstream, Func<Uri,ManagedSession> start)
        {
            return StartOwned(upstream,start,true);
        }

        private static RoutedSession StartOwned(Upstream upstream, Func<Uri,ManagedSession> start, bool acceptSocks)
        {
            var result = new RoutedSession();
            lock(result.gate)
            {
                result.Relay = new Relay(upstream, result.Owns, acceptSocks);
                try { result.Job = start(result.Relay.Endpoint); }
                catch { result.Dispose(); throw; }
            }
            return result;
        }
        bool Owns(int pid) { lock(gate) return Job != null && Job.ContainsProcess(pid); }
        public void Dispose()
        {
            lock(gate)
            {
                try { if(Relay!=null) Relay.Dispose(); }
                finally { if(Job!=null) Job.Dispose(); }
            }
        }
    }

    internal static class ModelCheck
    {
        internal static string FindBundledCli(string desktop)
        {
            string dir = Path.GetDirectoryName(desktop);
            foreach(string file in new [] { Path.Combine(dir,"resources","codex.exe"), Path.Combine(dir,"resources","bin","codex.exe") })
                if(File.Exists(file)) return file;
            return null;
        }

        public static async Task<string> Run(string desktop, string root, Upstream upstream, CancellationToken cancel,
            string codexHome = null)
        {
            string cli = FindBundledCli(desktop);
            if (cli == null) throw new FileNotFoundException("此桌面安装中未找到原生 Codex CLI。请在专用桌面会话中发送一条消息验证回复。");
            string account = codexHome ?? Path.Combine(root,"codex-home");
            if(!Directory.Exists(account)) throw new InvalidOperationException("请先从助手启动 Codex，并在所选档案中登录。");
            string workspace = Path.Combine(root, "checks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
            string response = Path.Combine(workspace,"reply.txt");
            string marker = "LINK-" + Guid.NewGuid().ToString("N").Substring(0,8);
            try
            {
                using(var session = RoutedSession.Start(upstream, delegate(Uri endpoint)
                {
                    string args = "exec --disable respect_system_proxy --disable system_proxy_fallback --ephemeral --skip-git-repo-check --sandbox read-only --output-last-message \"" + response + "\" \"Do not use tools. Reply with exactly " + marker + "\"";
                    return ManagedSession.Start(cli, args, workspace, Route.CodexEnvironment(endpoint,account), true);
                }))
                {
                    var time = Stopwatch.StartNew();
                    while(session.Job.IsRunning)
                    {
                        if(time.Elapsed.TotalSeconds > 90) throw new TimeoutException("90 秒内未收到完整回复。请在专用 Codex 会话里检查登录或重连提示。");
                        await Task.Delay(180,cancel).ConfigureAwait(false);
                    }
                    int open, established, failures; string latest;
                    session.Relay.Snapshot(out open,out established,out failures,out latest);
                    int? code = session.Job.RootExitCode;
                    if(code.GetValueOrDefault() != 0) throw new InvalidOperationException("模型校验进程退出（代码 " + code + "）。" + (latest.Length > 0 ? latest + "。" : "") + "请确认专用 Codex 会话已登录。");
                    if(!File.Exists(response) || new FileInfo(response).Length > 4096 || File.ReadAllText(response).Trim() != marker)
                        throw new InvalidOperationException("未收到本轮的校验回复。" + (latest.Length > 0 ? latest + "。" : "") + "请确认专用 Codex 已登录，并查看桌面会话的错误提示。");
                    if(established == 0) throw new InvalidOperationException("已收到模型回复，但未观测到本次验证进程的代理隧道，无法确认专用线路。");
                    return "Codex CLI 返回 " + marker + "，同一进程组已建立 " + established + " 条代理隧道。";
                }
            }
            finally
            {
                try { if(File.Exists(response)) File.Delete(response); Directory.Delete(workspace,false); } catch(IOException){} catch(UnauthorizedAccessException){}
            }
        }
    }
}
