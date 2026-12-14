using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        private sealed class BrowserSession : IDisposable
        {
            public readonly PreparedLine Line;
            public readonly RoutedSession Session;
            readonly AntigravityCallback callback;
            public int Errors;
            public bool Connected;
            public bool CoreFailed;
            public bool ForwardingFault;
            public readonly Stopwatch Startup=Stopwatch.StartNew();
            public bool MonitorChecked;

            public BrowserSession(PreparedLine line,RoutedSession session,AntigravityCallback callback=null)
            { Line = line; Session = session; this.callback=callback; }
            public void Dispose()
            {
                if (callback!=null) callback.Dispose();
                Session.Dispose(); Line.Dispose();
            }
        }

        readonly Dictionary<BrowserApp,BrowserSession> browsers = new Dictionary<BrowserApp,BrowserSession>();
        readonly Dictionary<BrowserApp,Forms.ToolStripMenuItem> browserItems = new Dictionary<BrowserApp,Forms.ToolStripMenuItem>();
        readonly Dictionary<BrowserApp,Tuple<long,long>> completedBrowserTraffic = new Dictionary<BrowserApp,Tuple<long,long>>();
        readonly HashSet<BrowserApp> installedBrowsers = new HashSet<BrowserApp>();
        bool HasActiveSessions { get { return current != null || browsers.Count > 0 || HasChromeAccount; } }

        void FindBrowserInstallations()
        {
            installedBrowsers.Clear();
            foreach (BrowserApp browser in BrowserApp.Managed)
            {
                try { if (browser.Locate() != null) installedBrowsers.Add(browser); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
            }
        }

        void UpdateBrowserActions(bool available)
        {
            foreach (BrowserApp browser in BrowserApp.Managed)
            {
                BrowserSession active;
                bool running = browsers.TryGetValue(browser,out active);
                string text = running ? browser.Name + (active.CoreFailed ? " · 线路中断" : active.Connected ? " · 专线中" : " · 已启动") :
                    installedBrowsers.Contains(browser) ? "启动 " + browser.Name : browser.Name + " · 待安装";
                string tip = installedBrowsers.Contains(browser) ? "用独立档案和当前专用线路打开 " + browser.Name : "安装后可从这里打开 " + browser.Name;
                view.SetBrowserAction(browser.Name,text,tip,available && !running);
                browserItems[browser].Text = text;
                browserItems[browser].Enabled = available && !running;
            }
        }

        void RequestBrowserLaunch(BrowserApp browser)
        {
            if (!TunReady || busy || exiting || closed || browsers.ContainsKey(browser)) return;
            if (trafficDialog != null) trafficDialog.Close();
            if (RequireLine()) Begin(token => LaunchBrowser(browser,token));
        }

        async Task LaunchBrowser(BrowserApp browser,CancellationToken token)
        {
            view.SetBrowserStatus("正在为 " + browser.Name + " 准备专线…",false);
            try
            {
                string path = await Task.Run(() => browser.Resolve(),token);
                if (browser == BrowserApp.Antigravity)
                    AntigravityProtocol.Protect(path,Path.Combine(root,"antigravity-protocol-original.txt"));
                using (var executable = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    token.ThrowIfCancellationRequested();
                    var line = BorrowTun(path);
                    AntigravityCallback callback = null;
                    try
                    {
                        if (browser == BrowserApp.Antigravity)
                            callback = new AntigravityCallback((url,cancel) =>
                                app.Dispatcher.InvokeAsync(() => ForwardAntigravityCallback(url,cancel)).Task.Unwrap());
                        var session = RoutedSession.StartBrowser(line.Upstream,endpoint => browser.Launch(path,root,endpoint));
                        browsers.Add(browser,new BrowserSession(line,session,callback));
                    }
                    catch { if (callback!=null) callback.Dispose(); line.Dispose(); throw; }
                }
                installedBrowsers.Add(browser);
                view.SetBrowserStatus(browser.Name + " 已启动，正在等待首个专线请求。",false);
                OnManagedAppStarted();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                Show();
                view.SetBrowserStatus(error.GetBaseException().Message,true);
            }
        }

        static bool CallbackLineReady(BrowserSession active)
        {
            return active.Session.Job.IsRootRunning && active.Session.Relay.IsListening && VerifiedRoute(active.Session,active.Line);
        }

        async Task<CallbackResult> ForwardAntigravityCallback(string url,CancellationToken token)
        {
            CallbackResult result = CallbackResult.HandlerUnavailable;
            int targetPid = 0;
            try
            {
                BrowserSession active;
                if (exiting || closed || !browsers.TryGetValue(BrowserApp.Antigravity,out active))
                    return result = CallbackResult.NoSession;
                if (!AntigravityProtocol.IsProtected()) return result;
                if (!TunReady || !CallbackLineReady(active)) return result = CallbackResult.LineUnavailable;
                string profile = BrowserApp.Antigravity.ProfilePath(root);
                if (AntigravityWindow.Find(active.Session.Job,profile) == IntPtr.Zero)
                    return result = CallbackResult.WindowUnavailable;

                int self; using (var owner = Process.GetCurrentProcess()) self = owner.Id;
                var upstream = active.Line.Upstream;
                using (var probe = new Relay(upstream,pid=>pid==self))
                    if (!await Route.CheckAntigravityAsync(probe.Endpoint,token))
                        return result = CallbackResult.LineUnavailable;

                BrowserSession stillActive;
                if (token.IsCancellationRequested || exiting || closed ||
                    !browsers.TryGetValue(BrowserApp.Antigravity,out stillActive) || stillActive != active)
                    return result = CallbackResult.NoSession;
                if (!TunReady || !CallbackLineReady(active) || active.Line.Upstream != upstream)
                    return result = CallbackResult.LineUnavailable;
                if (!AntigravityProtocol.IsProtected()) return result;

                if (!AntigravityWindow.Deliver(active.Session.Job,profile,url))
                    return result = CallbackResult.WindowUnavailable;
                targetPid = active.Session.Job.RootProcessId;
                return result = CallbackResult.Delivered;
            }
            catch (OperationCanceledException) { return result = CallbackResult.NoSession; }
            catch { return result = CallbackResult.HandlerUnavailable; }
            finally
            {
                // Callback contents never enter UI text, diagnostics or exception output.
                try
                {
                    File.AppendAllText(Path.Combine(root,"antigravity-callback.log"),DateTimeOffset.Now.ToString("o") +
                        " " + result + (targetPid != 0 ? " PID " + targetPid : "") + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static string CallbackStatus(CallbackResult result)
        {
            switch (result)
            {
                case CallbackResult.Invalid: return "此链接不是支持的 Antigravity 授权回跳。";
                case CallbackResult.NoSession: return "没有运行中的受管 Antigravity 窗口。请从专线助手启动 Antigravity，再重新授权。";
                case CallbackResult.LineUnavailable: return "Antigravity 专线尚未连通或已中断。恢复专线后，请重试授权回跳。";
                case CallbackResult.WindowUnavailable: return "原受管窗口尚未就绪。请回到 Antigravity，等窗口打开后重试授权回跳。";
                default: return "Windows 未能确认 Antigravity 回跳保护。请在专线助手中重新检查协议设置。";
            }
        }

        void RefreshBrowserSessions()
        {
            bool changed = false;
            foreach (var entry in browsers.ToArray())
            {
                BrowserApp browser = entry.Key;
                BrowserSession active = entry.Value;
                var job = active.Session.Job;
                var relay = active.Session.Relay;
                if (!job.IsRunning)
                {
                    long up, down;
                    BrowserTraffic(browser,out up,out down);
                    completedBrowserTraffic[browser] = Tuple.Create(up,down);
                    int? code = job.RootExitCode;
                    active.Dispose();
                    browsers.Remove(browser);
                    changed = true;
                    if (!active.Connected && code.GetValueOrDefault() != 0)
                    {
                        Show();
                        view.SetBrowserStatus(browser.Name + " 启动后退出（代码 " + code + "）。可重新打开。",true);
                    }
                    else view.SetBrowserStatus(browser.Name + " 已关闭，专线监听已释放。",false);
                    continue;
                }

                if (job.MonitorRequested && !active.MonitorChecked)
                {
                    bool found=MonitorAdapter.HasEndpoint(job,browser.ProfilePath(root));
                    if(found || active.Startup.Elapsed.TotalSeconds>=35)
                    {
                        active.MonitorChecked=true;
                        active.Startup.Stop();
                        view.SetAdaptation(found ? "CDP 已就绪" : "CDP 未就绪",
                            found ? "已核实本机调试端口属于本次 Antigravity 窗口。请在应用内打开 Context Monitor。" :
                            "专线会话已保留。未找到本次窗口的本机调试端口，请检查插件并在下次启动前重新适配。",!found);
                    }
                }
                int open, total, failures; string last;
                relay.Snapshot(out open,out total,out failures,out last);
                bool coreFailed = active.Line.Core != null && !active.Line.Core.IsRunning;
                if (coreFailed && !active.CoreFailed)
                {
                    view.SetBrowserStatus(browser.Name + " 的节点内核已退出，可在「维修」中检查。",true);
                    NoteFault("core");
                }
                else if (!coreFailed && failures > active.Errors && relay.HasUnrecoveredFailure)
                {
                    active.ForwardingFault=true;
                    view.SetBrowserStatus(browser.Name + " 连接中断 · " + last,true);
                    NoteFault("tunnel");
                }
                else if (!coreFailed && relay.HasVerifiedConnection && (active.ForwardingFault || !active.Connected))
                {
                    view.SetBrowserStatus(browser.Name + (active.ForwardingFault?" 已重新建立专线连接。":" 正在使用专线。"),false);
                    active.ForwardingFault=false;
                }
                if (total > 0 && !active.Connected) { active.Connected = true; changed = true; }
                active.Errors = failures;
                if (active.CoreFailed != coreFailed) { active.CoreFailed = coreFailed; changed = true; }
            }
            if (changed) Actions();
        }

        void BrowserTraffic(BrowserApp browser,out long upload,out long download)
        {
            Tuple<long,long> completed;
            completedBrowserTraffic.TryGetValue(browser,out completed);
            upload = completed == null ? 0 : completed.Item1;
            download = completed == null ? 0 : completed.Item2;
            BrowserSession active;
            if (browsers.TryGetValue(browser,out active))
            {
                upload += active.Session.Relay.UploadedBytes;
                download += active.Session.Relay.DownloadedBytes;
            }
        }
    }
}
