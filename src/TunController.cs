using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Forms=System.Windows.Forms;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        readonly Forms.ToolStripMenuItem tunItem,unlockItem;
        readonly bool strictControls;
        bool offlineLock;
        ConnectionMode selectedMode=ConnectionMode.Tun,activeMode=ConnectionMode.Tun;
        string ModeLabel {get{return ShellView.ModeName(selectedMode);}}
        internal void ReportRecovery(NetworkRecovery report)
        {
            try {offlineLock=TunFence.GlobalBlocked();}
            catch(IOException) {offlineLock=report.Failed;}
            string title=report.Failed?"修复未完成":report.Changed?"已清理专线设置":"本机检查完成";
            string tone=report.Failed?"error":report.Changed?"ok":"idle";
            view.SetStatus(title,report.Message,tone);
            RepairStatus(title,report.Message,tone);
            Actions();
        }
        ConnectionMode ReadMode()
        {
            string path=Path.Combine(root,"connection-mode.txt");
            try
            {
                if(offlineLock || !File.Exists(path) || new FileInfo(path).Length>32) return ConnectionMode.Tun;
                switch(File.ReadAllText(path).Trim()){case "normal":return ConnectionMode.Normal;case "smart":return ConnectionMode.Smart;default:return ConnectionMode.Tun;}
            }
            catch(IOException){return ConnectionMode.Tun;}catch(UnauthorizedAccessException){return ConnectionMode.Tun;}
        }
        bool SaveMode()
        {
            string path=Path.Combine(root,"connection-mode.txt");
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                if(selectedMode==ReadMode()) return true;
                try
                {
                    File.WriteAllText(temp,selectedMode.ToString().ToLowerInvariant());
                    if(File.Exists(path)) File.Replace(temp,path,null);else File.Move(temp,path);
                }
                finally{if(File.Exists(temp)) File.Delete(temp);}
                return true;
            }
            catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
        }
        void SelectMode(ConnectionMode mode)
        {
            if (tun != null || busy || tunChanging || exiting || closed || offlineLock)
            {
                Actions();
                return;
            }
            selectedMode = mode;
            if (settings.HasRoute) DescribeMode();
            Actions();
        }
        void DescribeMode()
        {
            string detail=selectedMode==ConnectionMode.Tun ? "运行时拦截公网直连，助手或内核退出后解除。" :
                selectedMode==ConnectionMode.Smart ? "跟随系统代理的应用走专线。公开下载先按规则核验，AI 辅助选择渠道。" :
                "跟随 Windows 系统代理的应用走专线。";
            if(selectedMode!=ConnectionMode.Tun) detail+=settings.AllowUnproxied?" 忽略代理的普通程序可按原路联网。":" 忽略代理的普通程序会被阻断。";
            view.SetStatus("等待开启服务",ModeLabel+"模式。"+detail,"idle");
        }
        EdgeSession edge;
        bool edgeStarting;
        readonly Forms.ToolStripMenuItem edgeItem;
        void OpenEdge()
        {
            var active=tun as GlobalTun;
            if(active==null || !TunReady || busy || edgeStarting)return;
            if(edge!=null) {
                var currentEdge=edge;
                Begin(async stop=>{
                    stop.ThrowIfCancellationRequested();
                    await currentEdge.NewTab();
                    view.SetBrowserStatus("已新建标签页。输入网址可打开网站，输入关键词可搜索。",false);
                });
                return;
            }
            Begin(async delegate(CancellationToken stop)
            {
                edgeStarting=true;
                view.SetEdge(false,false,true);
                EdgeSession opened;
                try
                {
                    var line=active.AppRoute;
                    var pages=active.PageProxy;
                    opened=await Task.Run(()=>EdgeSession.Start(line,pages,root,
                        plan=>app.Dispatcher.InvokeAsync(()=>tun==active && TunReady && PresentDownload(plan)).Task,
                        stop:stop),stop);
                }
                finally {edgeStarting=false;}
                if(stop.IsCancellationRequested || tun!=active || !TunReady){opened.Dispose();return;}
                edge=opened;
                OnManagedAppStarted();
                view.SetBrowserStatus("输入网址可访问其他网站。公开搜索和镜像目录优先直连，其他网页走专线。",false);
            });
        }
        void RefreshEdge()
        {
            if(edge==null || edge.Job.IsRootRunning)return;
            edge.Dispose();edge=null;Actions();
        }
        readonly Func<Settings,string,CancellationToken,Task<ITunSession>> openTun;
        ITunSession tun;
        CancellationTokenSource tunWork;
        PreparedLine RepairLine {get {var change=tun==null ? null : tun.NodeChange;return change==null ? desktopLine : change.Line;}}
        Relay RepairRelay {get {var change=tun==null ? null : tun.NodeChange;return change==null ? (current==null ? null : current.Relay) : change.Relay;}}
        bool tunChanging;
        bool testQueued, testRunning;
        Task quotaProbeDrain = Task.FromResult(0);
        bool reportedPause;
        bool TunReady {get {return !tunChanging && !exiting && !closed && tun!=null && tun.Ready && (!(tun is GlobalTun) || !((GlobalTun)tun).ExitPaused);}}
        void RestoreNetworking()
        {
            if(!strictControls || tun!=null || busy || exiting || closed || tunChanging) return;
            if(repair==null || !repair.Window.IsVisible) Show();
            Begin(async delegate
            {
                ResetRepairObservation();
                const string detail="正在核对专线规则和 Windows 代理。";
                view.SetStatus("正在离线修复",detail,"busy");
                RepairStatus("正在离线修复",detail,"busy");
                try {ReportRecovery(await Task.Run(()=>NetworkRecovery.Interactive()));}
                catch(Exception error)
                {
                    RepairStatus("修复未完成",error.Message,"error");
                    throw;
                }
            });
        }
        PreparedLine BorrowTun(string image=null)
        {
            if(!TunReady) throw new IOException("请先开启专线。");
            return PreparedLine.Borrow(tun.AppRoute,image==null ? null : tun.Protect(image));
        }

        void RequestTun()
        {
            if(busy || exiting || closed || tunChanging) return;
            if(tun==null && offlineLock) {RestoreNetworking();return;}
            if(tun==null && !RequireLine()) return;
            if(tun!=null && DownloadsActive) {
                if(!ConfirmDownloadStop("关闭服务"))return;
            }
            else if (tun != null && (HasActiveSessions || edge != null) &&
                System.Windows.MessageBox.Show(view.Window,
                    "关闭服务会结束助手托管的应用。请先保存工作，再关闭服务。",
                    "关闭服务",System.Windows.MessageBoxButton.OKCancel,System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxResult.Cancel) != System.Windows.MessageBoxResult.OK) return;
            Begin(async delegate(CancellationToken stop)
            {
                tunChanging=true;
                Actions();
                try
                {
                    if (tun != null)
                    {
                        await CloseTun(false);
                        return;
                    }
                    bool system=selectedMode!=ConnectionMode.Tun;
                    view.SetStatus("正在开启服务",system?"正在核验固定出口和本机系统代理。":"正在核对 Windows 网卡和 IPv4、IPv6 路由。","busy");
                    tun=system && strictControls ? await GlobalTun.StartSystem(settings,root,stop,selectedMode==ConnectionMode.Smart)
                        : await openTun(settings,root,stop);
                    activeMode=selectedMode;
                    offlineLock=false;
                    RefreshFoldDesk(true);
                    tunWork=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    chromeReconnect.Restart();
                    string detail=system?"美国静态出口已核实。Windows 系统代理已接入专线。":"美国静态出口已核实。可打开直连 Edge，或校验公开文件后下载。";
                    if(!SaveMode()) detail+=" 下次启动的模式偏好未能保存。";
                    view.SetStatus(ModeLabel+" 已就绪",detail,"ok");
                    QueueQuotaRefresh();
                }
                catch
                {
                    if(strictControls) try {offlineLock=TunFence.GlobalBlocked();} catch(IOException) {}
                    throw;
                }
                finally {tunChanging=false;}
            });
        }
        void RefreshTun()
        {
            var strict=tun as GlobalTun;
            if(strict!=null && !tunChanging && !exiting && !closed && reportedPause!=strict.ExitPaused){
                reportedPause=strict.ExitPaused;
                view.SetStatus(reportedPause?"正在复核静态出口":"美国静态出口已核实",reportedPause?
                    "专线流量已暂停。连续三次复核失败将关闭服务，解除全机拦截。" : "已恢复专线转发。",reportedPause?"busy":"ok");Actions();
            }
            if(tun==null || tunChanging || exiting || closed || tun.Ready) return;
            if(busy)
            {
                if(tunWork!=null && !tunWork.IsCancellationRequested)tunWork.Cancel();
                if(chromeStarting!=null && !chromeStarting.IsCancellationRequested)chromeStarting.Cancel();
                return;
            }
            Begin(async delegate
            {
                tunChanging=true;
                try {await CloseTun(true);}
                finally {tunChanging=false;}
            });
        }
        // Each cleanup is independent. A failed window, guard or cancellation
        // callback must not prevent releasing the other apps or the network.
        sealed class ExitCleanup
        {
            readonly System.Collections.Generic.List<string> errors=new System.Collections.Generic.List<string>();
            internal void Run(string label,Action work)
            {
                try { work(); }
                catch(Exception error) { errors.Add(label+" · "+error.GetBaseException().Message); }
            }
            internal async Task Wait(string label,Func<Task> work)
            {
                try { await work(); }
                catch(Exception error) { errors.Add(label+" · "+error.GetBaseException().Message); }
            }
            internal async Task Stop(string label,ManagedSession job,IDisposable owner)
            {
                await Wait(label,()=>StopAppOnExit(job));
                Run(label,owner.Dispose);
            }
            internal void Check()
            {
                if(errors.Count!=0)throw new InvalidOperationException(String.Join(Environment.NewLine,errors));
            }
        }

        async Task CloseTun(bool lost,ExitCleanup pending=null)
        {
            var cleanup=pending ?? new ExitCleanup();
            string active=ShellView.ModeName(activeMode);
            var closing=tun;
            try
            {
                if(tunWork!=null) cleanup.Run("服务任务",tunWork.Cancel);
                if(chromeStarting!=null) cleanup.Run("Chrome 启动",chromeStarting.Cancel);
                view.SetStatus("正在关闭 "+active,"正在锁定账号并关闭助手托管的服务。","busy");
                await cleanup.Wait("下载任务",DrainDownloads);
                await cleanup.Wait("额度检查",()=>quotaProbeDrain);
                await cleanup.Wait("Chrome 切换",()=>chromeTransition);
                if(edge!=null)
                {
                    await cleanup.Stop("直连 Edge",edge.Job,edge);
                    edge=null;
                }
                await cleanup.Wait("Chrome 账号",StopChromeAccount);
                if(current!=null)
                {
                    await cleanup.Stop("Codex",current.Job,current);
                    current=null;
                }
                if(desktopLine!=null){cleanup.Run("Codex 线路",desktopLine.Dispose);desktopLine=null;}
                foreach(var browser in new System.Collections.Generic.List<BrowserApp>(browsers.Keys))
                {
                    var session=browsers[browser];
                    await cleanup.Stop(browser.Name,session.Session.Job,session);
                    browsers.Remove(browser);
                }
            }
            finally
            {
                tun=null;
                if(tunWork!=null){cleanup.Run("服务任务",tunWork.Dispose);tunWork=null;}
                if(closing!=null)cleanup.Run(active,closing.Dispose);
                if(strictControls) try {offlineLock=TunFence.GlobalBlocked();} catch(IOException) {}
            }
            RefreshFoldDesk(true);
            view.SetRouteConnected(false);
            view.SetBrowserStatus("",false);
            view.SetRuntime("等待转发","暂无托管进程",lost ? "专线内核或网络连接已中断。" : "暂无失败记录");

            cleanup.Check();
            if(offlineLock)
                view.SetStatus("发现专线规则","请先关闭其他专线助手，再点「离线修复」。","error");
            else
                view.SetStatus(active+(lost ? " 已中断" : " 已关闭"),lost ?
                    "专线已停止。普通应用可使用原网络，若仍离线请从托盘点「离线修复本机网络」。" :
                    "已释放本次专线连接。",lost ? "error":"idle");
        }
    }
}
