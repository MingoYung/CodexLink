using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class ChromeAccountLayout
    {
        public readonly string DirectoryPath;
        public string Image { get { return Path.Combine(DirectoryPath,"accounts.vhdx"); } }
        public string Mounted { get { return Path.Combine(DirectoryPath,"volume"); } }
        public string Profile { get { return Path.Combine(Mounted,"profile"); } }
        public string Config { get { return Path.Combine(DirectoryPath,"vault-id.txt"); } }
        public bool IsConfigured { get { return File.Exists(Config) && File.Exists(Image); } }
        public static string OrdinaryProfile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Google","Chrome","User Data"); }
        }

        public ChromeAccountLayout(string root) { DirectoryPath = ChromeEntryPolicy.DirectoryIdentity(Path.Combine(root,"chrome-vault")); }

        public string Check(bool checkOrdinaryProfile)
        {
            if (!IsConfigured) throw new InvalidOperationException("Chrome 账号保护卷还没有配置。");
            string id = File.ReadAllText(Config).Trim();
            if (!Regex.IsMatch(id,@"\A[a-f0-9]{32}\z"))
                throw new InvalidDataException("Chrome 账号保护卷的标识无效。");
            if (checkOrdinaryProfile && (!File.Exists(OrdinaryProfile) ||
                File.ReadAllText(OrdinaryProfile).Trim() != "CodexLink Chrome " + id))
                throw new InvalidOperationException("普通 Chrome 的档案入口已变化，请核对账号隔离后再打开。");
            return id;
        }
    }

    internal static class ChromeAccount
    {


        public static async Task<int> Run(string root, TextReader commands, TextWriter updates, bool checkOrdinaryProfile,
            Uri fixturePage = null, int fixtureListenerDropMs = 0,ChromeTunLease tunLease=null)
        {
            using (var stopped = new CancellationTokenSource())
            {
                // The write end belongs to the tray process. EOF also covers its abnormal exit.
                var monitor = Task.Run(delegate
                {
                    try { commands.ReadLine(); }
                    finally { try { stopped.Cancel(); } catch (ObjectDisposedException) { } }
                });
                var token = stopped.Token;
                try
                {
                    if(checkOrdinaryProfile && (tunLease==null || !tunLease.Active)) throw new IOException("请先开启全局 TUN。");
                    var layout = new ChromeAccountLayout(root);
                    var id = layout.Check(checkOrdinaryProfile);
                    var entries = new ChromeEntryPolicy(layout);
                    if (!entries.Matches(false))
                        throw new InvalidOperationException("Chrome 访客入口策略未就绪，请核对档案保护设置。");
                    if (ChromeEntryPolicy.SingletonOwner(entries.Guest)!=0)
                        throw new InvalidOperationException("请先保存并关闭打开的 Chrome 访客窗口，随后会自动切换。");
                    var policy = new ChromeProxyPolicy(layout.DirectoryPath);
                    policy.CheckAvailable();
                    if (!policy.Matches(false))
                        throw new InvalidOperationException("Chrome 的访客路由未就绪，账号档案保持锁定。");
                    if (ChromeProfileDisk.IsAttached(layout.Image))
                        throw new InvalidOperationException("Chrome 账号卷已由其他进程打开。");
                    string image = BrowserApp.Chrome.Resolve();
                    using (var proxy = await ChromeProxy.Open(Settings.Read(root),root,token,tunLease==null ? null : tunLease.Route).ConfigureAwait(false))
                    {
                        var health=new ChromeHealth();
                        string startupFault=await health.CheckAsync(proxy.Relay.Endpoint,token,10000).ConfigureAwait(false);
                        if (startupFault!=null) throw ChromeHealth.Failure(startupFault);
                        token.ThrowIfCancellationRequested();
                        using (var fence=tunLease==null ? null : TunFence.Protect(new[]{image},null))
                        using (var recovery=ChromeEntryPolicy.StartHelper("--watch-chrome-entries",root))
                        {
                            bool armed=false;
                            try
                            {
                                using(var owner=Process.GetCurrentProcess())recovery.StandardInput.WriteLine(owner.Id);
                                recovery.StandardInput.Flush();
                                var ready = recovery.StandardOutput.ReadLineAsync();
                                if (await Task.WhenAny(ready,Task.Delay(5000,token)).ConfigureAwait(false)!=ready)
                                    throw new IOException("Chrome 访客恢复看护未就绪。");
                                string response=await ready;
                                Guid generation;
                                if(response==null || !response.StartsWith("ARMED ",StringComparison.Ordinal) ||
                                    !Guid.TryParseExact(response.Substring(6),"N",out generation))
                                    throw new IOException("Chrome 访客恢复看护未确认本次会话。");
                                armed=true;
                                token.ThrowIfCancellationRequested();
                                if (ChromeEntryPolicy.SingletonOwner(entries.Guest)!=0)
                                    throw new IOException("请先保存并关闭 Chrome 访客窗口，随后会自动切换。");
                                policy.SetRoute(true);
                                using (var volume=ChromeProfileDisk.Attach(layout.Image))
                                {
                                    await WaitForMount(Path.Combine(layout.Mounted,"vault-id.txt"),id,token).ConfigureAwait(false);
                                    if (!Directory.Exists(layout.Profile)) throw new DirectoryNotFoundException("账号卷中缺少 Chrome 档案。");
                                    token.ThrowIfCancellationRequested();
                                    entries.StageAccount();
                                    // The account process stays windowless until an ordinary launch activates it.
                                    string args="--user-data-dir=\""+layout.Profile+"\" --no-first-run --no-default-browser-check"+
                                        " --proxy-server="+ChromeProxyPolicy.Endpoint+
                                        " --no-startup-window --keep-alive-for-test --disable-quic --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
                                    using(var browser=ManagedSession.StartGuarded(entries.JobName+"."+generation.ToString("N"),image,args))
                                    {
                                        try
                                        {
                                            recovery.StandardInput.WriteLine(browser.RootProcessId);
                                            recovery.StandardInput.Flush();
                                            proxy.BindAccount(browser);
                                            await RequireSingleton(layout.Profile,browser,token).ConfigureAwait(false);
                                            if (recovery.HasExited || !policy.Matches(true)) throw new IOException("Chrome 账号保护未就绪。");
                                            if(tunLease!=null && !tunLease.Active) throw ChromeHealth.Failure("core");
                                            entries.PublishAccount();
                                            if (fixturePage!=null && !checkOrdinaryProfile && fixturePage.IsLoopback)
                                                using (Process.Start(image,"\""+fixturePage.AbsoluteUri+"\"")) { }
                                            updates.WriteLine("READY");
                                            updates.Flush();
                                            if (!checkOrdinaryProfile && fixtureListenerDropMs>0)
                                            {
                                                var ignored=Task.Delay(fixtureListenerDropMs,token).ContinueWith(
                                                    task=>{ if (!task.IsCanceled) proxy.Relay.Dispose(); },TaskScheduler.Default);
                                            }
                                            await Watch(browser,proxy,policy,entries,recovery,health,checkOrdinaryProfile ? root : null,token,tunLease).ConfigureAwait(false);
                                        }
                                        finally
                                        {
                                            proxy.Relay.Dispose();
                                            entries.LockAccountEntries();
                                            string detail;
                                            if (!browser.TryStop(1200,1600,out detail)) throw new IOException(detail);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                proxy.Relay.Dispose();
                                try { recovery.StandardInput.Close(); } catch(IOException) { }
                                if (!recovery.WaitForExit(6000)) throw new IOException("Chrome 账号锁定仍在完成。");
                                if (armed && (recovery.ExitCode!=0 || !policy.Matches(false))) entries.RestoreIdleGuest();
                            }
                        }
                    }
                    return 0;
                }
                catch (OperationCanceledException) { return 0; }
                catch (Exception error)
                {
                    updates.WriteLine("ERROR " + error.GetBaseException().Message.Replace('\r',' ').Replace('\n',' '));
                    updates.Flush();
                    return 1;
                }
            }
        }

        static async Task WaitForMount(string marker,string expected,CancellationToken token)
        {
            for (int i=0; i<50; i++)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(marker))
                {
                    if (File.ReadAllText(marker).Trim() != expected)
                        throw new InvalidDataException("Chrome 账号卷的身份与配置不符。");
                    return;
                }
                await Task.Delay(100,token).ConfigureAwait(false);
            }
            throw new IOException("Windows 未能开放已配置的 Chrome 账号卷。");
        }

        static async Task RequireSingleton(string profile,ManagedSession browser,CancellationToken token)
        {
            for (int i=0;i<100;i++)
            {
                token.ThrowIfCancellationRequested();
                int owner=ChromeEntryPolicy.SingletonOwner(profile);
                if (owner==browser.RootProcessId && browser.ContainsProcess(owner)) return;
                if (owner!=0 || browser.RootExitCode.HasValue) break;
                await Task.Delay(50,token).ConfigureAwait(false);
            }
            throw new InvalidOperationException("未能核实 Chrome 原生入口属于受保护进程，当前使用访客模式。");
        }

        static Task Watch(ManagedSession browser,ChromeProxy proxy,ChromeProxyPolicy policy,ChromeEntryPolicy entries,
            Process recovery,ChromeHealth health,string journalRoot,CancellationToken token,ChromeTunLease tunLease)
        {
            bool paused=false;
            return ChromeHealth.WatchAsync(
                ()=>!token.IsCancellationRequested,
                ()=>
                {
                    if(tunLease!=null && !tunLease.Active) return "core";
                    if(recovery.HasExited) return "chrome_guard";
                    if(!proxy.Relay.IsListening) return "chrome_listener";
                    if(proxy.Line.Core!=null && !proxy.Line.Core.IsRunning) return "core";
                    if(!entries.Matches(!paused) || !policy.Matches(true)) return "chrome_policy";
                    if(browser.RootExitCode.HasValue || !browser.IsRunning) return "chrome_browser";
                    return null;
                },
                ()=>proxy.Relay.ClientFailureCount,
                cancel=>health.CheckAsync(proxy.Relay.Endpoint,cancel),token,suspend:hold=>
                {
                    if(hold)
                    {
                        proxy.Relay.SetApplicationPaused(true);
                        entries.LockAccountEntries();
                        paused=true;
                        if(journalRoot!=null) RepairJournal.RecordChrome(journalRoot,"chrome_hold","chrome_timeout");
                    }
                    else
                    {
                        if(ChromeEntryPolicy.SingletonOwner(entries.Guest)!=0) throw ChromeHealth.Failure("chrome_policy");
                        if(tunLease!=null && !tunLease.Active) throw ChromeHealth.Failure("core");
                        entries.StageAccount();
                        entries.PublishAccount();
                        proxy.Relay.SetApplicationPaused(false);
                        paused=false;
                        if(journalRoot!=null) RepairJournal.RecordChrome(journalRoot,"chrome_resume","event");
                    }
                },confirm:cancel=>health.CheckAsync(proxy.Relay.Endpoint,cancel,10000));
        }
    }
}
