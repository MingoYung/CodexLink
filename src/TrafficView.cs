using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        readonly Func<string,ClashProfile> findTrafficProfile;
        Window trafficDialog;
        readonly QuotaHistory quota = new QuotaHistory();
        DateTime proxyChecked;

        ClashProfile ReadQuotaProfile(string file)
        {
            if(String.IsNullOrEmpty(file)) return null;
            try { return findTrafficProfile(file); }
            catch(IOException) { return null; }
            catch(UnauthorizedAccessException) { return null; }
            catch(InvalidDataException) { return null; }
            catch(FormatException) { return null; }
        }

        void RecordQuota(ClashProfile profile,SubscriptionSnapshot snapshot)
        {
            if(snapshot!=null) quota.Record(root,profile,snapshot.Usage);
        }

        // Activation and the connectivity test share the same quota cache as the dialog.
        // Keep the request outside the latency measurement and application startup path.
        async void QueueQuotaRefresh()
        {
            try
            {
                if(closed || exiting || tun==null || tunWork==null) return;
                var stop=tunWork.Token;
                var upstream=tun.AppRoute;
                string file=settings.ClashProfileFile;
                var profile=await Task.Run(()=>ReadQuotaProfile(file),stop);
                if(profile==null || !profile.CanRefresh || stop.IsCancellationRequested || file!=settings.ClashProfileFile) return;
                await QueryQuota(profile,upstream,stop);
            }
            catch(Exception) { /* The next explicit refresh can recover. Retain the last verified reading. */ }
        }

        internal async Task RefreshQuotaForProbe(Uri relay,CancellationToken stop)
        {
            try
            {
                if(relay==null || !relay.IsLoopback) return;
                string file=settings.ClashProfileFile;
                var profile=await Task.Run(()=>ReadQuotaProfile(file),stop);
                if(profile!=null && profile.CanRefresh && !stop.IsCancellationRequested && settings.ClashProfileFile==file)
                    await quota.Refresh(root,profile,()=>profile.Refresh(relay,stop),stop);
            }
            catch(Exception) { /* A quota failure is independent of the route probe. */ }
        }

        Task<PlanUsage> QueryQuota(ClashProfile profile,Upstream upstream,CancellationToken stop)
        {
            var selected=settings;
            return quota.Refresh(root,profile,async delegate
            {
                using(var line=upstream!=null ? PreparedLine.Borrow(upstream) : await PreparedLine.Open(selected,root,stop).ConfigureAwait(false))
                using(var self=Process.GetCurrentProcess())
                using(var relay=new Relay(line.Upstream,pid=>pid==self.Id))
                    return await profile.Refresh(relay.Endpoint,stop).ConfigureAwait(false);
            },stop);
        }

        void UpdateSystemProxyNotice()
        {
            if ((DateTime.UtcNow - proxyChecked).TotalSeconds < 4) return;
            proxyChecked = DateTime.UtcNow;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    bool enabled = key != null && (Equals(key.GetValue("ProxyEnable"), 1) ||
                        !String.IsNullOrWhiteSpace(key.GetValue("AutoConfigURL") as string));
                    var active=tun as GlobalTun;
                    if(active!=null && active.UsesSystemProxy)
                    {
                        bool changed=!LanProxy.Local(active.SystemProxyPort).Same(LanProxy.Read());
                        view.SetSystemProxyNotice(changed,changed?"Windows 系统代理已被其他程序更改。助手托管的应用仍使用专线。":null);
                    }
                    else view.SetSystemProxyNotice(enabled);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        void OpenTraffic()
        {
            if (closed || exiting) return;
            if (trafficDialog != null)
            {
                if (trafficDialog.WindowState == WindowState.Minimized) trafficDialog.WindowState = WindowState.Normal;
                trafficDialog.Activate();
                return;
            }
            if (!view.Window.IsVisible || view.Window.WindowState == WindowState.Minimized) Show();
            ClashProfile profile = ReadQuotaProfile(settings.ClashProfileFile);

            Window owner = view.Window;
            var layout = (ScrollViewer)((DataTemplate)owner.FindResource("TrafficLayout")).LoadContent();
            var dialog = new Window {
                Title = "套餐流量", Owner = owner, Content = layout, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize, Width = Math.Min(480, Math.Max(360, owner.ActualWidth)),
                MinWidth = 330, MinHeight = 300, SizeToContent = SizeToContent.Height,
                MaxHeight = SystemParameters.WorkArea.Height - 28,
                FontFamily = owner.FontFamily, FontSize = owner.FontSize,
                Foreground = (Brush)owner.FindResource("Ink"), Background = (Brush)owner.FindResource("Surface"),
                UseLayoutRounding = true, Language = owner.Language
            };
            var remaining = (TextBlock)layout.FindName("PlanRemaining");
            var detail = (TextBlock)layout.FindName("PlanDetail");
            var meter = (ProgressBar)layout.FindName("PlanMeter");
            var status = (TextBlock)layout.FindName("PlanStatus");
            var usagePanel = (StackPanel)layout.FindName("PlanUsagePanel");
            var used = (TextBlock)layout.FindName("PlanUsed");
            var total = (TextBlock)layout.FindName("PlanTotal");
            var totals = (ItemsControl)layout.FindName("SessionTraffic");
            var muted = (Brush)owner.FindResource("Muted");
            var problem = new SolidColorBrush(Color.FromRgb(162,54,33));
            var active = new SolidColorBrush(Color.FromRgb(33,89,214));
            var confirmed = new SolidColorBrush(Color.FromRgb(0,121,108));
            status.Foreground = muted;
            var bulk = (TextBlock)layout.FindName("BulkTraffic");
            var refresh = (Button)layout.FindName("RefreshPlan");
            var close = (Button)layout.FindName("CloseTraffic");
            dialog.Resources.MergedDictionaries.Add(owner.Resources);

            Action updateTotals = delegate
            {
                long upload = current == null ? previousUpload : current.Relay.UploadedBytes;
                long download = current == null ? previousDownload : current.Relay.DownloadedBytes;
                int row=0;
                SetTransfer(totals,row++,"Codex",upload,download);
                foreach (BrowserApp browser in BrowserApp.Managed)
                {
                    BrowserTraffic(browser,out upload,out download);
                    if (upload != 0 || download != 0 || browsers.ContainsKey(browser))
                        SetTransfer(totals,row++,browser.Name,upload,download);
                }
                while(totals.Items.Count>row) totals.Items.RemoveAt(totals.Items.Count-1);
                var strict=tun as GlobalTun;
                bulk.Text=strict==null?"智能或 TUN 模式可监测大流量。":strict.WatchesTransfers?strict.Transfers.Summary:"常规模式通过专线转发。";
            };
            Action<PlanUsage, string> show = delegate(PlanUsage usage, string source)
            {
                if (usage == null)
                {
                    remaining.Text = "暂无套餐数据";
                    detail.Text = profile == null ? "在设置中读取 Clash 缓存后，可在这里查看套餐余量。" : "本地缓存没有套餐用量。";
                    remaining.FontSize = 22;
                    usagePanel.Visibility = Visibility.Collapsed;
                    return;
                }
                remaining.FontSize = 32;
                remaining.Text = PlanUsage.Format(usage.Remaining);
                double value = 100.0 * (usage.Total - usage.Remaining) / usage.Total;
                used.Text = "已用 " + PlanUsage.Format(usage.Total - usage.Remaining);
                total.Text = "共 " + PlanUsage.Format(usage.Total);
                detail.Text = source + "  " + usage.Updated.ToLocalTime().ToString("MM-dd HH:mm") +
                    (usage.Expires.HasValue ? "　到期 " + usage.Expires.Value.ToLocalTime().ToString("yyyy-MM-dd") : "");
                double previous=meter.Value;
                meter.BeginAnimation(ProgressBar.ValueProperty,null);
                meter.Value = value;
                meter.Foreground = usage.Remaining==0 ? problem : active;
                if(usagePanel.IsVisible && SystemParameters.ClientAreaAnimation && Math.Abs(previous-value)>0.1)
                    meter.BeginAnimation(ProgressBar.ValueProperty,new DoubleAnimation(previous,value,TimeSpan.FromMilliseconds(190)) {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
                    });
                usagePanel.Visibility = Visibility.Visible;
            };
            PlanUsage verified=quota.Last(root,profile);
            bool canQuery=profile!=null && profile.CanRefresh;
            if(verified!=null) show(verified,"套餐方返回");
            else if(!canQuery) show(profile==null ? null : profile.CachedUsage,"Clash 缓存于");
            else
            {
                remaining.FontSize=22;
                remaining.Text="正在查询…";
                detail.Text="";
                usagePanel.Visibility=Visibility.Collapsed;
            }
            refresh.IsEnabled = canQuery;
            if (!refresh.IsEnabled)
            {
                refresh.Visibility = Visibility.Collapsed;
                if (profile != null) status.Text = "此套餐未提供可查询的 HTTPS 订阅地址。";
            }
            refresh.ToolTip = "重新向套餐方查询剩余流量。";
            close.Click += delegate { dialog.Close(); };
            Func<bool> stillBound=delegate
            {
                var bound=ReadQuotaProfile(settings.ClashProfileFile);
                if(bound!=null && bound.UsageKey==profile.UsageKey) return true;
                remaining.FontSize=22;
                remaining.Text="套餐已变更";
                detail.Text="重新打开后查看当前套餐。";
                usagePanel.Visibility=Visibility.Collapsed;
                refresh.Visibility=Visibility.Collapsed;
                status.Text="";
                return false;
            };
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
            {
                var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                clock.Tick += delegate { updateTotals(); };
                var token = cancel.Token;
                RoutedEventHandler query = null;
                query = async delegate(object sender,RoutedEventArgs args)
                {
                    bool opening=Object.ReferenceEquals(sender,dialog);
                    dialog.Loaded -= query;
                    if (!refresh.IsEnabled || token.IsCancellationRequested) return;
                    if(opening && !quota.IsRefreshing(profile) && verified!=null && verified.Updated<=DateTimeOffset.UtcNow &&
                        DateTimeOffset.UtcNow-verified.Updated<TimeSpan.FromSeconds(45))
                    {
                        status.Text="";
                        return;
                    }
                    refresh.IsEnabled = false;
                    status.Foreground = active;
                    status.Text = "正在向套餐方查询…";
                    try
                    {
                        var service=tun;
                        var lifetime=tunWork==null ? shutdown.Token : tunWork.Token;
                        PlanUsage usage=await QueryQuota(profile,service==null ? null : service.AppRoute,lifetime);
                        if (token.IsCancellationRequested || !stillBound()) return;
                        verified=usage;
                        show(usage, "套餐方返回");
                        status.Foreground = confirmed;
                        status.Text = "余量已更新。";
                        refresh.Content = "再次刷新";
                    }
                    catch (OperationCanceledException)
                    {
                        if(!token.IsCancellationRequested && stillBound())
                        {
                            show(verified ?? profile.CachedUsage,verified==null ? "Clash 缓存于" : "套餐方返回");
                            status.Foreground=problem;
                            status.Text="查询已中断，可重新刷新。";
                        }
                    }
                    catch (Exception error)
                    {
                        if (!token.IsCancellationRequested && stillBound())
                        {
                            show(verified ?? profile.CachedUsage,verified==null ? "Clash 缓存于" : "套餐方返回");
                            var cause=error.GetBaseException();
                            status.Foreground=problem;
                            status.Text = cause is IOException || cause is TimeoutException ?
                                cause.Message : "暂时无法查询套餐余量。";
                            if(verified!=null || profile.CachedUsage!=null) status.Text+="当前显示上次记录的余量。";
                            refresh.Content = "重试";
                        }
                    }
                    finally { if (!token.IsCancellationRequested) refresh.IsEnabled = true; }
                };
                refresh.Click += query;
                // Each open creates one window. A retry uses the same guarded request.
                dialog.Loaded += query;
                dialog.ContentRendered += delegate { close.Focus(); };
                dialog.Closed += delegate { cancel.Cancel(); };
                trafficDialog = dialog;
                try { updateTotals(); clock.Start(); dialog.ShowDialog(); }
                finally { clock.Stop(); cancel.Cancel(); trafficDialog = null; }
            }
        }

        static void SetTransfer(ItemsControl table,int index,string name,long upload,long download)
        {
            var row=new[] {name,PlanUsage.Format(upload),PlanUsage.Format(download)};
            if(index==table.Items.Count) table.Items.Add(row);
            else
            {
                var previous=(string[])table.Items[index];
                if(previous[0]!=name || previous[1]!=row[1] || previous[2]!=row[2])
                    table.Items[index]=row;
            }
        }
    }
}
