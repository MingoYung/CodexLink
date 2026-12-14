using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        readonly ChromeAccountLayout chromeAccountLayout;
        Process chromeAccountGuard;
        Task chromeTransition = Task.FromResult(0);
        CancellationTokenSource chromeStarting;
        readonly ChromeReconnect chromeReconnect = new ChromeReconnect();
        bool chromeChanging, waitingForGuest;
        const string GuestStatus = "正在准备账号档案…";
        string chromeAccountStatus = GuestStatus;
        bool chromeAccountError;
        bool HasChromeAccount { get { return chromeAccountGuard != null || chromeChanging; } }

        bool ChromeAccountOnline(ChromeEntryPolicy entries)
        {
            return chromeAccountGuard != null && !chromeAccountGuard.HasExited && entries.Matches(true) &&
                new ChromeProxyPolicy(chromeAccountLayout.DirectoryPath).Matches(true);
        }

        void InitializeChromeMode()
        {
            if (!chromeAccountLayout.IsConfigured) return;
            try
            {
                chromeAccountLayout.Check(true);
                var entries=new ChromeEntryPolicy(chromeAccountLayout);
                if (!entries.Installed) entries.Install();
                else entries.RestoreIdleGuest();

            }
            catch(Exception e) { chromeAccountStatus=e.GetBaseException().Message; chromeAccountError=true; }
        }

        void UpdateChromeAccountStatus()
        {
            if(chromeAccountLayout==null){view.SetChromeStatus("",false);return;}
            bool ready=TunReady;
            string status;
            if(offlineLock || (tun!=null && !ready))
                status="专线未就绪，Chrome 公网访问已阻断。";
            else if(!chromeAccountLayout.IsConfigured)
                status="Chrome 账号保护卷尚未配置。";
            else if(!ready)
                status="桌面 Chrome 使用访客直连。";
            else status=chromeAccountStatus;
            view.SetChromeStatus(status,chromeAccountError && ready);
        }

        async Task StartChromeAccount(CancellationToken token)
        {
            chromeAccountStatus = "正在校验 Chrome 专线…";
            chromeAccountError = false;
            UpdateChromeAccountStatus();
            Process guard = null;
            OperationCanceledException cancelled = null;
            try
            {
                if(!TunReady) throw new IOException("请先开启代理服务。");
                string handoff=tun.ChromeLease();
                guard = ChromeEntryPolicy.StartHelper("--chrome-account-tun-session",root);
                guard.StandardInput.WriteLine(handoff);
                guard.StandardInput.Flush();
                var ready = guard.StandardOutput.ReadLineAsync();
                if (await Task.WhenAny(ready,Task.Delay(25000,token)) != ready)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("账号 Chrome 启动超时，档案保持锁定。");
                }
                string response = await ready;
                if (response != "READY")
                    throw new IOException(GuardError(response));
                token.ThrowIfCancellationRequested();
                chromeAccountStatus = "账号模式 · 专线已验证，所有 Chrome 入口均使用账号档案。";
                chromeAccountGuard = guard;
                guard = null;
                chromeReconnect.Ready(DateTime.UtcNow);
                RepairJournal.RecordChrome(root,"chrome_ready","event");
            }
            catch (OperationCanceledException error) { cancelled = error; }
            catch (Exception error)
            {
                if(TunReady) ReportChromeFailure("chrome_retry",error.GetBaseException().Message,"chrome_start");
            }
            if (guard != null) await FinishGuard(guard);
            if (cancelled != null) throw cancelled;
        }

        static string GuardError(string response)
        {
            return response != null && response.StartsWith("ERROR ",StringComparison.Ordinal) ? response.Substring(6) :
                "Chrome 账号保护进程已退出。";
        }

        void ReportChromeFailure(string eventId,string message,string fallback)
        {
            chromeAccountStatus="账号已锁定。"+message+" 后台会自动重试。";
            chromeAccountError=true;
            RepairJournal.RecordChrome(root,eventId,ChromeHealth.StageFor(message,fallback));
        }

        async Task StopChromeAccount()
        {
            if (chromeAccountGuard == null) return;
            var guard = chromeAccountGuard;
            chromeAccountGuard = null;
            await FinishGuard(guard);
            var entries=new ChromeEntryPolicy(chromeAccountLayout);
            if (!entries.Matches(false) || !new ChromeProxyPolicy(chromeAccountLayout.DirectoryPath).Matches(false))
                entries.RestoreIdleGuest();
            chromeAccountStatus = GuestStatus;
            chromeAccountError = false;
        }

        static async Task FinishGuard(Process guard)
        {
            using (guard)
            {
                try { guard.StandardInput.Close(); } catch (IOException) { }
                if (await Task.Run(() => guard.WaitForExit(6000))) return;
                try { guard.Kill(); } catch (InvalidOperationException) { }
                if (!await Task.Run(() => guard.WaitForExit(3000)))
                    throw new IOException("Chrome 账号保护进程未确认退出。");
            }
        }

        void RefreshChromeAccount()
        {
            if (chromeAccountLayout==null || !chromeAccountLayout.IsConfigured || closed || exiting || chromeChanging) return;
            if (chromeAccountGuard!=null && chromeAccountGuard.HasExited)
            {
                using (var guard=chromeAccountGuard)
                {
                    chromeAccountGuard=null;
                    if(TunReady)
                    {
                        string message=GuardError(guard.StandardOutput.ReadLine());
                        ReportChromeFailure("chrome_lock",message,"chrome_guard");
                        chromeReconnect.Failed(DateTime.UtcNow);
                    }
                    else
                    {
                        chromeAccountError=false;
                        chromeAccountStatus=GuestStatus;
                    }
                }
                Actions();
            }
            if(chromeAccountGuard!=null && TunReady)
            {
                bool online=ChromeAccountOnline(new ChromeEntryPolicy(chromeAccountLayout));
                string note=online ? "账号模式 · 专线已验证，所有 Chrome 入口均使用账号档案。" : "专线正在复核，账号流量已暂停，窗口暂时保留。";
                if(chromeAccountStatus!=note) {chromeAccountStatus=note;UpdateChromeAccountStatus();}
            }
            if (!TunReady)
            {
                if(chromeAccountGuard!=null && !tunChanging) chromeTransition=ChangeChromeMode();
                return;
            }
            if (chromeAccountGuard!=null || busy || !chromeReconnect.Due(DateTime.UtcNow,true)) return;
            if (!settings.HasRoute)
            {
                const string noRoute="账号已锁定。请先设置专用线路。";
                if(chromeAccountStatus!=noRoute) { chromeAccountStatus=noRoute;Actions(); }
                return;
            }
            if (waitingForGuest && ChromeEntryPolicy.SingletonOwner(new ChromeEntryPolicy(chromeAccountLayout).Guest)!=0) return;
            chromeTransition=ChangeChromeMode();
        }

        async Task ChangeChromeMode()
        {
            chromeChanging=true;
            bool attempted=TunReady;
            try
            {
                if (!TunReady) { await StopChromeAccount(); return; }
                waitingForGuest=ChromeEntryPolicy.SingletonOwner(new ChromeEntryPolicy(chromeAccountLayout).Guest)!=0;
                if (waitingForGuest)
                {
                    chromeAccountStatus="当前为访客。保存并关闭访客窗口后，会自动切换账号模式。";
                    chromeAccountError=false;
                    attempted=false;
                    return;
                }
                using(chromeStarting=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
                    await StartChromeAccount(chromeStarting.Token);
            }
            catch(OperationCanceledException) { chromeAccountStatus=GuestStatus; chromeAccountError=false; }
            catch(Exception e)
            {
                if(TunReady) ReportChromeFailure("chrome_retry",e.GetBaseException().Message,"chrome_start");
                else { chromeAccountStatus=e.GetBaseException().Message;chromeAccountError=true; }
            }
            finally
            {
                chromeChanging=false; chromeStarting=null;
                if(attempted && TunReady && chromeAccountGuard==null && !exiting && !closed)
                    chromeReconnect.Failed(DateTime.UtcNow);
                if (!closed) Actions();
            }
        }
    }
}
