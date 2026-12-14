using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CodexLink
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args) { Run(args,GlobalTun.Start); }
        internal static void Run(string[] args,Func<Settings,string,CancellationToken,Task<ITunSession>> openTun)
        {
            if(ManagedSession.TryRunWatcher(args)) return;
            if(NetworkRecovery.TryCommand(args)) return;
            AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
            AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
            BundledLibraries.Register();
            if(DownloadCommand.TryCommand(args)) return;
            if(args.Length==2 && args[0]=="--own-system-proxy")
            {
                int port;
                Environment.ExitCode=Int32.TryParse(args[1],out port) && port>0 && port<=65535 ? SystemProxyLease.RunWatcher(port):1;
                return;
            }
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CodexLink","GlassDesktop");
            if (args.Length > 0 && args[0] == AntigravityProtocol.Switch)
            {
                CallbackResult result = CallbackResult.Invalid;
                if (args.Length == 2)
                {
                    try { result = AntigravityCallback.Send(args[1]); }
                    catch { result = CallbackResult.HandlerUnavailable; }
                }
                Environment.ExitCode = (int)result;
                if (result != CallbackResult.Delivered)
                    MessageBox.Show(Controller.CallbackStatus(result),"Antigravity 授权回跳",MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            if (args.Length == 2 && args[0] == "--protect-antigravity-protocol")
            {
                try
                {
                    if (!Path.IsPathRooted(args[1])) throw new ArgumentException();
                    AntigravityProtocol.Protect(BrowserApp.Antigravity.Resolve(),Path.GetFullPath(args[1]));
                }
                catch { Environment.ExitCode = (int)CallbackResult.HandlerUnavailable; }
                return;
            }
            if (args.Length==2 && (args[0]=="--watch-chrome-entries" || args[0]=="--restore-chrome-guest") && Path.IsPathRooted(args[1]))
            {
                bool watch=args[0]=="--watch-chrome-entries";
                if (watch && (!Console.IsInputRedirected || !Console.IsOutputRedirected)) return;
                try
                {
                    using(var pipe=new StreamReader(Console.OpenStandardInput(),System.Text.Encoding.UTF8))
                    using(var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)) {AutoFlush=true})
                        ChromeEntryPolicy.Recover(Path.GetFullPath(args[1]),watch,pipe,output);
                }
                catch { Environment.ExitCode=1; }
                return;
            }
            if (args.Length == 2 && (args[0] == "--chrome-account-tun-session" || args[0]=="--chrome-account-session") &&
                System.Text.RegularExpressions.Regex.IsMatch(args[1], @"^[A-Za-z]:[\\/]"))
            {
                if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return;
                var utf8 = new System.Text.UTF8Encoding(false);
                using (var commands = new StreamReader(Console.OpenStandardInput(),utf8))
                using (var updates = new StreamWriter(Console.OpenStandardOutput(),utf8) { AutoFlush = true })
                {
                    if(args[0]=="--chrome-account-session") {updates.WriteLine("ERROR 请先用新版助手开启 TUN。");Environment.ExitCode=1;return;}
                    try {
                        using(var lease=ChromeTunLease.Read(commands))
                            Environment.ExitCode=ChromeAccount.Run(Path.GetFullPath(args[1]),commands,updates,true,tunLease:lease).GetAwaiter().GetResult();
                    }
                    catch {updates.WriteLine("ERROR 全局 TUN 会话已失效。");Environment.ExitCode=1;}
                }
                return;
            }
            bool custom = args.Length == 2 && args[0] == "--data-dir" &&
                System.Text.RegularExpressions.Regex.IsMatch(args[1], @"^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+\\[^\\/]+)");
            if (args.Length > 0 && !custom) { MessageBox.Show("可用参数为 --data-dir 加绝对目录路径。","专线助手"); return; }
            if(custom)
            {
                try
                {
                    string full = Path.GetFullPath(args[1]);
                    root = full.Length > Path.GetPathRoot(full).Length ? full.TrimEnd(Path.DirectorySeparatorChar) : full;
                }
                catch(Exception e) { MessageBox.Show("数据目录无效。" + e.Message,"专线助手"); return; }
            }
            string hash;
            using(var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant()))).Replace("-","").Substring(0,24);
            string user = WindowsIdentity.GetCurrent().User.Value + "." + hash;
            bool first;
            using(var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexLink.Show." + user))
            using(var owner = new Mutex(true, @"Local\CodexLink.Instance." + user, out first))
            {
                if(!first) { activation.Set(); return; }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    NetworkRecovery recovery=null;
                    if(!custom && openTun==(Func<Settings,string,CancellationToken,Task<ITunSession>>)GlobalTun.Start)
                        recovery=NetworkRecovery.Run(false);

                    using(var controller = new Controller(app,root,new DesktopCodex(), !custom,openTun:openTun))
                    {
                        if(recovery!=null && (recovery.Failed || recovery.Changed)) controller.ReportRecovery(recovery);
                        var watcher = ThreadPool.RegisterWaitForSingleObject(activation,delegate { if(!app.Dispatcher.HasShutdownStarted) app.Dispatcher.BeginInvoke((Action)controller.Show); },null,Timeout.Infinite,false);
                        try { controller.Show(); app.Run(); }
                        finally { watcher.Unregister(null); }
                    }
                }
                catch(Exception e) { MessageBox.Show(e.GetBaseException().Message,"专线助手",MessageBoxButton.OK,MessageBoxImage.Error); }
                finally { owner.ReleaseMutex(); }
            }
        }
    }

    internal sealed partial class Controller : IDisposable
    {
        readonly Application app;
        readonly ShellView view;
        readonly Forms.NotifyIcon tray;
        readonly Forms.ContextMenuStrip menu;
        readonly Forms.ToolStripMenuItem testItem, launchItem, modelItem, settingsItem, exitItem, quitItem;
        WindowPreferences windowPreferences;
        readonly DispatcherTimer timer;
        readonly string root;
        readonly IAppTarget target;
        Icon icon;
        CancellationTokenSource shutdown = new CancellationTokenSource();
        Settings settings;
        RoutedSession current;
        PreparedLine desktopLine;
        ImportedNode selectedNode;
        string selectedProfileFile = "";
        long previousUpload, previousDownload;
        bool busy, exiting, closed, desktopStarted;
        int lastTotal, lastErrors;
        string recentFailure = "";
        Task operation = Task.FromResult(0);

        public Controller(Application app,string root,IAppTarget target,bool useRegularByDefault = false,
            Func<string,ClashProfile> findTrafficProfile = null,ITunSession existingTun = null,Func<Settings,string,CancellationToken,Task<ITunSession>> openTun=null)
        {
            this.app = app; this.root = root; this.target = target; tun=existingTun; this.openTun=openTun??GlobalTun.Start;
            strictControls=this.openTun==(Func<Settings,string,CancellationToken,Task<ITunSession>>)GlobalTun.Start && existingTun==null;
            if(strictControls) try {offlineLock=TunFence.GlobalBlocked();} catch(IOException){}
            if(existingTun==null) selectedMode=ReadMode();
            var chromeLayout = new ChromeAccountLayout(root);
            if (useRegularByDefault || chromeLayout.IsConfigured) chromeAccountLayout = chromeLayout;
            this.findTrafficProfile = findTrafficProfile ?? (file => ClashProfiles.Find(ClashProfiles.ProfileDirectory,file));
            view = new ShellView(); app.MainWindow = view.Window;
            string settingsError = null;
            try { settings = Settings.Read(root, useRegularByDefault); }
            catch(Exception) { settings = new Settings { UseRegularData = useRegularByDefault }; settingsError = "已保存的设置无法读取。请重新导入线路。"; }
            ShowSavedSettings();
            if(settingsError != null) view.SetStatus("请检查连接设置",settingsError,"error");
            else if(offlineLock) view.SetStatus("发现专线规则","请先关闭其他专线助手，再点「离线修复」。","error");
            else if(settings.HasRoute) DescribeMode();
            else view.SetStatus("尚未设置专用线路","读取 Clash 本地缓存或导入节点后，可由助手独立连接。","idle");
            view.TunRequested += RequestTun; view.DownloadRequested += OpenDownload; view.EdgeRequested += OpenEdge;
            view.ModeSelected += SelectMode;
            view.TestRequested += RequestTest; view.LaunchRequested += RequestLaunch;
            view.ModelRequested += ConfirmModel;
            view.RepairRequested += OpenRepair;
            view.AdaptRequested += RequestAdaptation;
            view.ImportRequested += ImportFile;
            view.ImportCachedRequested += ImportCached;
            view.NodeSyncRequested += RequestNodeSync;
            view.TrafficRequested += OpenTraffic;
            view.AntigravityRequested += delegate { RequestBrowserLaunch(BrowserApp.Antigravity); };
            view.SaveRequested += Save; view.BrowseRequested += Browse;
            string preferencesError="";
            try { windowPreferences=WindowPreferences.Read(root); }
            catch(Exception) { windowPreferences=new WindowPreferences(); preferencesError="窗口设置无法读取，已使用默认值。"; }
            view.SetWindowPreferences(windowPreferences.HideAfterLaunch,windowPreferences.QuitWithApps,preferencesError);
            view.WindowPreferencesChanged+=SaveWindowPreferences;
            view.HideRequested += view.Window.Hide; view.ExitRequested += Exit;
            view.Window.Closing += delegate(object sender,System.ComponentModel.CancelEventArgs args)
            { if (!closed && !app.Dispatcher.HasShutdownStarted) { args.Cancel = true; view.Window.Hide(); } };
            app.SessionEnding += delegate { closed = true; shutdown.Cancel(); };

            menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示专线助手",null,delegate { Show(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            tunItem=Add("开启服务",RequestTun);
            testItem = Add("检测连接",delegate { Show(); RequestTest(); });
            unlockItem=Add("离线修复本机网络",RestoreNetworking);
            menu.Items.Add(new Forms.ToolStripSeparator());
            launchItem = Add("启动 Codex",RequestLaunch);
            foreach (var browser in BrowserApp.Managed)
                browserItems.Add(browser,Add("启动 " + browser.Name,delegate { RequestBrowserLaunch(browser); }));
            if (chromeAccountLayout != null) InitializeChromeMode();
            edgeItem=Add("打开直连 Edge",OpenEdge);
            downloadItem=Add("直连下载",OpenDownload);
            modelItem = Add("测试模型回复…",delegate { Show(); ConfirmModel(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            Add("套餐流量",OpenTraffic);
            Add("故障维修",OpenRepair);
            settingsItem = Add("连接设置",delegate { Show(); view.ShowSettings(); });
            nodeSyncItem = Add("同步节点配置",delegate { Show(); RequestNodeSync(); });
            providerRotateItem=Add("更换端口",delegate {Show();RequestPortRotation();});
            providerLoginItem=Add("手动登录官网",delegate {Show();OpenProviderLogin();});
            providerVaultItem=Add("授权保险库自动重登",delegate {Show();RequestProviderVault();});
            Add("关于与开源许可",About);
            menu.Items.Add(new Forms.ToolStripSeparator());
            exitItem = Add("统一退出",Exit);
            exitItem.ToolTipText=ExitHelp();
            quitItem=Add("退出专线助手",delegate { FinishSession(true); });
            quitItem.ToolTipText="关闭受管应用、代理服务和助手。";
            RefreshApplicationIcon();
            tray = new Forms.NotifyIcon { Icon = icon, Text = "专线助手", ContextMenuStrip = menu, Visible = true };
            tray.BalloonTipClicked += delegate { OpenRepair(); };
            tray.MouseClick += delegate(object sender,Forms.MouseEventArgs e) { if(e.Button == Forms.MouseButtons.Left) Show(); };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            timer.Tick += delegate
            {
                UpdateSystemProxyNotice();
                if (++iconTicks >= 10) RefreshApplicationIcon();
                try
                {
                    RefreshTun();
                    if(tunChanging || exiting || closed)return;
                    RefreshChromeAccount(); RefreshBrowserSessions(); RefreshSession(); RefreshEdge();
                    RefreshRouteMotion(); RefreshFoldDesk();
                    PollNodeChanges();
                    PollProviderRecovery();
                }
                catch(Exception e)
                {
                    view.SetRouteConnected(false);
                    view.SetStatus("进程状态暂不可用",e.Message,"error");
                }
            };
            InitializeFoldDesk();
            InitializeRepair();
            InitializeProviderRecovery();
            timer.Start(); Actions();
        }
        void RefreshRouteMotion()
        {
            view.SetRouteConnected(!exiting && !closed &&
                ((current != null && VerifiedRoute(current,desktopLine)) ||
                 browsers.Values.Any(browser => VerifiedRoute(browser.Session,browser.Line)) ||
                 (chromeAccountGuard != null && ChromeAccountOnline(new ChromeEntryPolicy(chromeAccountLayout)))));
        }

        static bool VerifiedRoute(RoutedSession session, PreparedLine line)
        {
            var core = line.Core;
            return session.Relay.HasVerifiedConnection && (core == null || core.IsRunning) && session.Job.IsRunning;
        }

        Forms.ToolStripMenuItem Add(string title,Action action)
        { var item = new Forms.ToolStripMenuItem(title); item.Click += delegate { action(); }; menu.Items.Add(item); return item; }
        public void Show()
        {
            if(closed) return;
            RefreshApplicationIcon();
            UpdateSystemProxyNotice();
            FindBrowserInstallations();
            UpdateBrowserActions(TunReady && !busy && !exiting);
            view.Window.Show();
            if(view.Window.WindowState == WindowState.Minimized) view.Window.WindowState = WindowState.Normal;
            view.Window.Activate();
        }
        void Actions()
        {
            bool available = !busy && !exiting && !closed;
            bool services=available && TunReady;
            bool launch = services && current == null;
            bool edit = available && tun==null && !HasActiveSessions;
            view.SetActions(services,launch,edit,!exiting && !closed);
            view.SetTun(tun!=null,tunChanging,available,offlineLock,selectedMode,activeMode);
            tunItem.Text=tun!=null ? "关闭服务" : "开启服务";
            unlockItem.Visible=strictControls;unlockItem.Enabled=available && !tunChanging && tun==null;
            tunItem.Enabled=available && !tunChanging && !offlineLock;
            var canTest = !testRunning && !testQueued && !exiting && !closed;
            view.SetTestAvailability(canTest,testQueued);
            testItem.Enabled = canTest;
            if (available && testQueued) app.Dispatcher.BeginInvoke((Action)StartQueuedTest);
            modelItem.Enabled = services;
            launchItem.Enabled = launch; settingsItem.Enabled = available; exitItem.Enabled = quitItem.Enabled = !exiting && !closed;
            view.SetSettingsAccess(available);
            launchItem.Text = settings.HasRoute ? "启动 Codex" : "设置专用线路";
            UpdateBrowserActions(services);
            bool canEdge=services && tun is GlobalTun && !edgeStarting;
            edgeItem.Text=edge==null?"打开直连 Edge":"新建 Edge 标签页";
            downloadItem.Enabled=services || downloadPanes.Count!=0;
            view.SetEdge(canEdge,edge!=null,edgeStarting);edgeItem.Enabled=canEdge;
            UpdateChromeAccountStatus();
            UpdateRepairActions();
            UpdateNodeSyncActions(available);
            view.SetAdapterEnabled(available && !tunChanging);
            UpdateProviderActions();
        }
        void ShowSavedSettings()
        {
            view.SetSettings(settings.Label, settings.Executable, settings.UseRegularData,settings.AllowUnproxied);
            view.SetLaunchReady(settings.HasRoute);
        }
        bool RequireLine()
        {
            if (settings.HasRoute) return true;
            Show();
            view.ShowSettings();
            view.SetStatus("先设置专用线路","可直接读取 Clash 本地缓存，也可导入本地节点文件。","idle");
            return false;
        }
        void RequestTest()
        {
            if (testRunning || testQueued || exiting || closed) return;
            testQueued = true;
            if (busy) Actions();
            else StartQueuedTest();
        }

        void StartQueuedTest()
        {
            if (!testQueued || busy || exiting || closed) return;
            testQueued = false;
            testRunning = true;
            Begin(async token => {
                try { await Test(token); }
                finally { testRunning = false; }
            });
        }
        void RequestLaunch()
        {
            if (trafficDialog != null) trafficDialog.Close();
            if (TunReady && RequireLine()) Begin(Launch,"launch");
        }
        void Begin(Func<CancellationToken,Task> work,string faultOnError = "")
        {
            if(busy || exiting || closed) return;
            busy = true; Actions();
            operation = Run(work,faultOnError);
        }
        async Task Run(Func<CancellationToken,Task> work,string faultOnError)
        {
            try { await work(tunWork==null ? shutdown.Token : tunWork.Token); }
            catch(OperationCanceledException) {}
            catch(Exception e)
            {
                if (!exiting)
                {
                    Exception cause = e.GetBaseException();
                    recentFailure = cause.Message;
                    if(faultOnError.Length > 0 && !(cause is DesktopInstanceConflictException)) NoteFault(faultOnError);
                    view.SetStatus("操作未完成",recentFailure,"error");
                    if(current == null) view.SetRuntime("等待转发","暂无托管进程",recentFailure);
                    if(faultOnError == "launch") Show();
                }
            }
            finally { busy = false; if(!closed) Actions(); }
        }
        void Save()
        {
            if(busy || exiting || tun!=null || HasActiveSessions) return;
            try
            {
                string address = view.ProxyDraft.Length == 0 ? settings.Address : view.ProxyDraft;
                if(address.Length != 0) Upstream.Parse(address);
                string file = view.AppPath.Trim().Trim('"');
                if(file.Length != 0 && !DesktopCodex.Suitable(file)) throw new ArgumentException("请选择已安装的 Codex 桌面程序。留空可自动查找。");
                var next = new Settings { Address = address, Executable = file, UseRegularData = view.UseRegularData,AllowUnproxied=view.AllowUnproxied };
                if(view.ProxyDraft.Length == 0)
                {
                    bool picked = selectedNode != null && view.ImportedDraft.Length > 0 && selectedNode.Name == view.ImportedDraft;
                    next.NodeJson = picked ? selectedNode.Json : settings.NodeJson;
                    next.NodeName = picked ? selectedNode.Name : settings.NodeName;
                    next.ClashProfileFile = picked ? selectedProfileFile : settings.ClashProfileFile;
                    if (picked) next.Address = "";
                }
                if(next.NodeJson.Length > 0) NodeImport.Validate(next.NodeJson);
                next.Save(root); settings = next; RefreshRecoveryTarget(); ResetRepairObservation();
                recentFailure = ""; selectedNode = null; selectedProfileFile = ""; ShowSavedSettings();
                view.SetStatus("设置已保存", settings.HasRoute ?
                    "现在可以测试连接，开启服务后可启动专线应用。" : "可在连接设置中导入独立节点。", "idle");
                view.SetRuntime("等待转发","暂无托管进程","暂无失败记录");
                UpdateSystemProxyNotice();
                Actions();
            }
            catch(Exception e) { view.SetStatus("设置未保存",e.Message,"error"); }
        }
        void ImportFile()
        {
            if(busy || exiting || tun!=null || HasActiveSessions) return;
            var file = new Microsoft.Win32.OpenFileDialog {Title = "选择本地 Clash 配置",Filter = "Clash 配置 (*.yaml;*.yml;*.json)|*.yaml;*.yml;*.json",CheckFileExists = true};
            if(file.ShowDialog(view.Window) != true) return;
            SelectNode(file.FileName);
        }
        void ImportCached()
        {
            if(busy || exiting || tun!=null || HasActiveSessions) return;
            SelectNode(null);
        }
        void SelectNode(string file)
        {
            Begin(async delegate(CancellationToken cancel)
            {
                ClashProfile profile = null;
                var nodes = await Task.Run(delegate
                {
                    try
                    {
                        if (file == null) profile = ClashProfiles.Current(ClashProfiles.ProfileDirectory);
                        else if (String.Equals(Path.GetDirectoryName(file), ClashProfiles.ProfileDirectory, StringComparison.OrdinalIgnoreCase))
                            profile = ClashProfiles.Find(ClashProfiles.ProfileDirectory, Path.GetFileName(file));
                    }
                    catch (IOException) { if (file == null) throw new InvalidOperationException("无法读取本机 Clash 缓存。可用「选择配置文件」导入。"); }
                    return NodeImport.Read(file ?? profile.Path);
                });
                cancel.ThrowIfCancellationRequested();
                if(nodes.Count == 0) throw new InvalidDataException("配置中没有可独立使用的节点。请选择包含节点的 YAML 配置。");
                int suggested = profile == null ? -1 : nodes.FindIndex(n => n.Name == profile.SelectedNode && n.Json != null);
                int? index = view.PickNode(nodes.Select(n=>n.Name + "  ·  " + n.Description).ToArray(), suggested);
                if(index.HasValue)
                {
                    var node = nodes[index.Value];
                    if(String.IsNullOrEmpty(node.Json)) throw new InvalidDataException(node.Description);
                    selectedNode = node;
                    selectedProfileFile = profile == null ? "" : profile.FileName;
                    view.SetImportedDraft(selectedNode.Name);
                }
            });
        }
        void About()
        {
            if(exiting || closed) return;
            Show();
            var a = typeof(Program).Assembly;
            var info = new System.Text.StringBuilder("专线助手  " + FileVersionInfo.GetVersionInfo(a.Location).FileVersion +
                "\r\n\r\nClash Verge Rev 2.4.3 · Mihomo v1.19.15\r\nhttps://github.com/clash-verge-rev/clash-verge-rev/releases/tag/v2.4.3\r\nhttps://github.com/MetaCubeX/mihomo/tree/c5fe3670eff8ac030702959099505522aa7c0caa\r\n\r\nYamlDotNet 16.3.0 · Antoine Aubry and contributors\r\nhttps://github.com/aaubry/YamlDotNet/tree/v16.3.0\r\n");
            info.AppendLine("CodexLink · 仅限非商业用途 · PolyForm Noncommercial 1.0.0");
            foreach(string resource in new [] {"CodexLink.NOTICE","CodexLink.LICENSE","Mihomo.LICENSE","YamlDotNet.LICENSE","WebView2.LICENSE","AntigravityLanguage.LICENSE"})
            {
                using(var s = a.GetManifestResourceStream(resource))
                    if(s != null) using(var reader = new StreamReader(s)) info.AppendLine().AppendLine(reader.ReadToEnd());
            }
            var pane = new System.Windows.Controls.TextBox { Text = info.ToString(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,Padding = new Thickness(16), BorderThickness = new Thickness(0) };
            var dialog = new Window {Owner = view.Window,Title = "关于与开源许可",Width = Math.Min(620,SystemParameters.WorkArea.Width), Height = Math.Min(510,SystemParameters.WorkArea.Height),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,Content = pane };
            dialog.ShowDialog();
        }
        void Browse()
        {
            var d = new Microsoft.Win32.OpenFileDialog {Title = "选择 Codex 桌面程序",Filter = "Codex 桌面可执行文件 (*.exe)|*.exe",CheckFileExists = true};
            if(d.ShowDialog(view.Window) == true) view.AppPath = d.FileName;
        }
        async Task Test(CancellationToken cancel)
        {
            if (!settings.HasRoute)
            {
                bool connected = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
                string local = connected ? "Windows 检测到可用网络接口。" : "Windows 未检测到可用网络接口。";
                view.SetStatus("尚未配置测试线路",local+" 请在设置中导入节点或填写上游代理，再测试专线。","idle");
                return;
            }
            if (tun != null && !TunReady)
            {
                string reason = tun.Ready ? "专线正在复核出口，公网请求已暂停。" : "当前服务的代理核心或网络路由不可用。";
                view.SetStatus("当前专线未就绪",reason,"error");
                return;
            }
            bool offline = tun == null;
            view.SetStatus("正在检测线路",offline ? "正在通过已配置的上游建立临时测试连接。" : "通过当前服务连接 Codex 并验证 TLS。","busy");
            view.SetTestInProgress(true);
            try
            {
                RouteResult result;
                string detail;
                int pid; using(var self = Process.GetCurrentProcess()) pid = self.Id;
                var line = offline ? await PreparedLine.Open(settings,root,cancel) : BorrowTun();
                Relay relay = null;
                Task quota = null;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    relay = new Relay(line.Upstream,id => id == pid);
                    if (quotaProbeDrain.IsCompleted)
                        quota = RefreshQuotaForProbe(relay.Endpoint,cancel);
                    result = await Route.ProbeAsync(relay.Endpoint,cancel);
                    cancel.ThrowIfCancellationRequested();
                    detail = result.Detail + Environment.NewLine + "新建连接 · " + result.Timing;
                    RepairJournal.Append(root,"service_probe",new RepairReport(!String.IsNullOrEmpty(settings.NodeJson)){
                        Probe=result,Stage=result.Stage,StatusCode=result.StatusCode,ElapsedMs=result.ElapsedMs,
                        Action="none",Outcome=result.Success?"passed":"failed"});
                }
                finally
                {
                    if (quota != null) quotaProbeDrain=ReleaseProbeAfterQuota(quota,relay,line);
                    else { if(relay!=null) relay.Dispose(); line.Dispose(); }
                }
                if(!result.Success)
                {
                    if(!offline && NodeSync.IsTransportFailure(result.Stage,result.StatusCode) && NodeSync.IsBound(settings))
                    {
                        var sync=await SyncNode(false,false,cancel);
                        if(sync.Status==NodeSyncStatus.Updated) return;
                        detail+=" "+NodeSyncDetail(sync);
                    }
                    recentFailure = detail; NoteFault(result.Stage);
                }
                else { recentFailure = ""; ClearFault(); }
                if(offline) detail += " 本次使用临时线路，代理服务已关闭。";
                view.SetStatus(result.Success ? "Codex 服务响应 "+RouteResult.Duration(result.ElapsedMs) : "线路检测未通过",detail,result.Success ? "ok" : "error");
                if(current == null) view.SetRuntime("等待 Codex 转发","暂无托管进程",recentFailure.Length == 0 ? "暂无失败记录" : recentFailure);
            }
            finally { view.SetTestInProgress(false); }
        }
        static async Task ReleaseProbeAfterQuota(Task quota,Relay relay,PreparedLine line)
        {
            try { await quota.ConfigureAwait(false); }
            catch(Exception) { /* Quota lookup has its own status and cannot invalidate a connectivity result. */ }
            finally { if(relay!=null) relay.Dispose(); line.Dispose(); }
        }

        async Task Launch(CancellationToken cancel)
        {
            if(current != null) return;
            view.SetStatus("正在启动 Codex","正在准备专用数据目录和应用线路。","busy");
            string path = await Task.Run(delegate { string exe = target.Resolve(settings.Executable); target.CheckExternalInstance(exe); return exe; });
            cancel.ThrowIfCancellationRequested();
            var active=tun as GlobalTun;
            var desktop=target as DesktopCodex;
            var adapter=desktop==null ? null : await Task.Run(()=>CodexAdapter.Scan(root),cancel);
            cancel.ThrowIfCancellationRequested();
            if(!TunReady || active!=(tun as GlobalTun)) throw new OperationCanceledException();
            // Bind the firewall and the launch to the very same adapter decision.
            var launcher=adapter==null ? null : adapter.AvoidFailedLaunch(failedPluginAttempt).Launcher;
            lastPluginAttempt=launcher==null ? null : adapter.AttemptKey;
            if(adapter!=null && (launcher==null || adapter.Repaired))
                view.SetAdaptation(launcher==null ? "原版启动" : "已重新匹配","Codex · "+adapter.Reason,launcher==null);
            var line = active!=null && active.UsesSystemProxy && desktop!=null ?
                PreparedLine.Borrow(active.AppRoute,active.ProtectBundle(path,desktop.ProtectedLaunchers(path,root,launcher))) : BorrowTun(path);
            try { current = RoutedSession.Start(line.Upstream,endpoint => desktop==null ?
                target.Launch(path,root,endpoint,settings.UseRegularData) :
                desktop.LaunchPrepared(path,root,endpoint,settings.UseRegularData,launcher)); }
            catch(System.ComponentModel.Win32Exception) { line.Dispose(); RememberPluginFailure(); throw; }
            catch { line.Dispose(); throw; }
            desktopLine = line;
            var strict=tun as GlobalTun;
            if(strict!=null && strict.WatchesTransfers)
            {
                current.Relay.LargeTransfer=strict.Transfers.Observe;
                current.Relay.ObserveUntaggedClient=TransferWatch.EligibleProcess;
            }
            ResetRepairObservation();
            lastTotal = lastErrors = 0; recentFailure = "";
            previousUpload = previousDownload = 0;
            desktopStarted = current.Job.WindowExecutable == null;
            view.SetStatus("正在启动 Codex",launcher==null ? "正在打开受保护的原版 Codex 窗口。" : "正在通过插件启动本次专线窗口。","busy");
            if(desktopStarted) OnManagedAppStarted();
        }
        void ConfirmModel()
        {
            if(busy || exiting) return;
            if(!TunReady || !RequireLine()) return;
            if(MessageBox.Show(view.Window,"会使用当前选择的 Codex 档案发一条简短的测试消息，检查模型能否通过专线回复。可能消耗少量模型额度。继续测试吗？","测试模型回复",MessageBoxButton.OKCancel,MessageBoxImage.Information) == MessageBoxResult.OK)
                Begin(CheckModel,"model");
        }
        async Task CheckModel(CancellationToken cancel)
        {
            view.SetStatus("正在测试模型回复","已开始单轮测试，最多等待 90 秒。","busy");
            string path = await Task.Run(() => target.Resolve(settings.Executable));
            var profile = CodexProfile.Resolve(path,root,settings.UseRegularData);
            cancel.ThrowIfCancellationRequested();
            string message;
            using(var line = BorrowTun())
                message = await ModelCheck.Run(path,root,line.Upstream,cancel,profile.Home);
            cancel.ThrowIfCancellationRequested();
            ClearFault(true);
            view.SetStatus("已收到模型回复",message,"ok");
        }
        void RefreshSession()
        {
            if(exiting || current == null || repairWorking) return;
            int open,total,fail; string latest;
            current.Relay.Snapshot(out open,out total,out fail,out latest);
            if (fail > lastErrors) recentFailure = DateTime.Now.ToString("HH:mm:ss") + "  " + latest;
            var members = current.Job.Members();
            if (!desktopStarted && members.Any(m => String.Equals(m.Path, current.Job.WindowExecutable, StringComparison.OrdinalIgnoreCase)))
            {
                desktopStarted = true;
                OnManagedAppStarted();
                if (!busy) view.SetStatus("Codex 已启动","正在等待受管进程首次通过此线路建立隧道。","idle");
            }
            if(members.Length == 0)
            {
                int? exitCode = current.Job.RootExitCode;
                previousUpload = current.Relay.UploadedBytes;
                previousDownload = current.Relay.DownloadedBytes;
                current.Dispose(); current = null;
                desktopLine.Dispose(); desktopLine = null; ResetRepairObservation();
                bool launchFailed = !desktopStarted || exitCode.GetValueOrDefault() != 0;
                string message = "托管进程已全部结束，专用监听端口已释放。";
                if(!desktopStarted)
                {
                    if(lastPluginAttempt!=null && exitCode.GetValueOrDefault()!=0)
                    {
                        RememberPluginFailure();
                        message="插件启动失败。再次点击「启动 Codex」将使用受保护的原版。";
                    }
                    else message="未检测到本次受管 Codex 窗口。请重新启动。";
                }
                else if(total == 0) message += "本次未观测到代理隧道。";
                if(exitCode.GetValueOrDefault() != 0) message += "根进程退出码 " + exitCode + "。";
                if(launchFailed) { recentFailure = message; NoteFault("launch"); }
                if(!busy) view.SetStatus(launchFailed ? "Codex 启动未完成" : "Codex 已关闭",
                    message + (latest.Length > 0 ? " 最近失败：" + latest + "。" : ""), !launchFailed && fail == 0 ? "idle":"error");
                view.SetRuntime("本次已建立 " + total + " 条隧道","暂无托管进程",recentFailure.Length == 0 ? "暂无失败记录" : recentFailure);
                if(!desktopStarted) Show();
                Actions(); return;
            }
            if(desktopLine.Core != null && !desktopLine.Core.IsRunning)
            {
                recentFailure = "本次受管的节点内核已退出。"; NoteFault("core");
                if(!busy) view.SetStatus("节点内核已退出","打开「维修」可检查线路并恢复内核。","error");
            }
            else if(fail > lastErrors)
            {
                NoteFault("tunnel");
                if(!busy) view.SetStatus("上游连接失败",latest + "。请检查节点状态或代理凭据，再检测线路。","error");
            }
            else if(total > lastTotal && !busy && desktopStarted)
            {
                ClearFault();
                view.SetStatus("专用线路使用中","Codex 已通过专线建立连接。","ok");
            }
            if(!busy) { lastErrors = fail; lastTotal = total; }
            string names = String.Join("、",members.GroupBy(m=>m.Name).Select(g=>g.Key + (g.Count() == 1 ? "" : " × " + g.Count())));
            view.SetRuntime("活动 " + open + "　累计 " + total + "　失败 " + fail,
                (members.Length + (desktopLine.Core == null ? 0 : 1)) + " 个 · " + names + (desktopLine.Core == null ? "" : "、节点内核 PID " + desktopLine.Core.ProcessId),recentFailure.Length == 0 ? "暂无失败记录" : recentFailure);
        }
        static Task StopAppOnExit(ManagedSession job)
        {
            return Task.Run(() =>
            {
                string detail;
                try { if (job.TryStop(2200,3000,out detail)) return; }
                catch (Exception error) { detail = error.Message; }
                throw new InvalidOperationException(detail);
            });
        }

        string ExitHelp()
        {
            return windowPreferences.QuitWithApps ? "关闭受管应用、代理服务和助手。" : "关闭受管应用和代理服务，返回助手。";
        }

        void SaveWindowPreferences(bool hideAfterLaunch,bool quitWithApps)
        {
            string error="";
            try
            {
                var updated=new WindowPreferences(hideAfterLaunch,quitWithApps);
                updated.Save(root);
                windowPreferences=updated;
            }
            catch(Exception ex) { error="窗口设置未保存。"+ex.GetBaseException().Message; }
            view.SetWindowPreferences(windowPreferences.HideAfterLaunch,windowPreferences.QuitWithApps,error);
            exitItem.ToolTipText=ExitHelp();
        }

        void OnManagedAppStarted()
        {
            if(windowPreferences.HideAfterLaunch && !exiting && !closed && !view.InSettings &&
                !view.Window.OwnedWindows.Cast<Window>().Any(window=>window.IsVisible))
                view.Window.Hide();
        }

        void Exit() { FinishSession(windowPreferences.QuitWithApps); }

        async void FinishSession(bool quitAssistant)
        {
            if(exiting || closed) return;
            if(DownloadsActive && !ConfirmDownloadStop(quitAssistant?"退出专线助手":"统一退出"))return;
            exiting=true;
            testQueued=false;
            timer.Stop();
            Actions();
            try
            {
                view.SetRouteConnected(false);
                view.SetStatus("正在统一退出","正在关闭受管应用并释放专用线路…","busy");
                var cleanup=new ExitCleanup();
                cleanup.Run("桌面连接",EndFoldDesk);
                if(trafficDialog!=null)cleanup.Run("流量窗口",trafficDialog.Close);
                cleanup.Run("助手任务",shutdown.Cancel);
                if(providerLogin!=null)cleanup.Run("登录窗口",providerLogin.Dispose);
                if(tunWork!=null)cleanup.Run("服务任务",tunWork.Cancel);
                await cleanup.Wait("当前操作",()=>operation);
                if(tun!=null || HasActiveSessions || edge!=null || desktopLine!=null)
                    await CloseTun(false,cleanup);
                else
                {
                    await cleanup.Wait("额度检查",()=>quotaProbeDrain);
                    await cleanup.Wait("Chrome 切换",()=>chromeTransition);
                }
                cleanup.Check();
                if(quitAssistant)
                {
                    closed=true;
                    app.Shutdown();
                }
                else if(!closed)
                {
                    ResetRepairObservation();
                    view.SetRuntime("等待转发","暂无托管进程","暂无失败记录");
                    view.SetBrowserStatus("",false);
                    recentFailure="";
                    lastPluginAttempt=null;
                    previousUpload=previousDownload=0;
                    reportedPause=false;
                    view.SetStatus("代理服务已关闭","受管应用已退出，可选择模式重新开启服务。","idle");
                    Show();
                }
            }
            catch(Exception ex) { view.SetStatus("退出尚未完成",ex.GetBaseException().Message,"error"); Show(); }
            finally
            {
                if(!closed)
                {
                    shutdown.Dispose();
                    shutdown=new CancellationTokenSource();
                    if(tun!=null && tunWork!=null && tunWork.IsCancellationRequested)
                    {
                        tunWork.Dispose();
                        tunWork=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    }
                    exiting=false;
                    timer.Start();
                    Actions();
                }
            }
        }
        public void Dispose()
        {
            closed=true; timer.Stop();
            var cleanup=new ExitCleanup();
            cleanup.Run("桌面连接",EndFoldDesk);
            cleanup.Run("助手任务",shutdown.Cancel);
            if(chromeAccountGuard!=null)cleanup.Run("Chrome 账号",()=>chromeAccountGuard.StandardInput.Close());
            if(current!=null)cleanup.Run("Codex",current.Dispose);
            if(desktopLine!=null)cleanup.Run("Codex 线路",desktopLine.Dispose);
            foreach(var browser in browsers)cleanup.Run(browser.Key.Name,browser.Value.Dispose);
            if(edge!=null){cleanup.Run("直连 Edge",edge.Dispose);edge=null;}
            if(providerLogin!=null)cleanup.Run("登录窗口",providerLogin.Dispose);
            if(tun!=null)cleanup.Run("专线服务",tun.Dispose);
            if(tunWork!=null)cleanup.Run("服务任务",tunWork.Dispose);
            tray.Visible=false; tray.Dispose(); menu.Dispose(); icon.Dispose(); shutdown.Dispose();
            cleanup.Check();
        }
    }
}
