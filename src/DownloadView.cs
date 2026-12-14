using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Forms=System.Windows.Forms;

namespace CodexLink
{
    internal sealed class DownloadPane
    {
        internal readonly Window Window;
        internal readonly TextBox Input;
        internal readonly Button Save,Another;
        internal DownloadMeter Meter=new DownloadMeter();
        internal CancellationTokenSource Cancel=new CancellationTokenSource();
        internal Task Work=Task.FromResult(0);
        internal bool Finished,Running,Choosing,Closed;
        internal string Destination;
        readonly Button secondary;
        readonly TextBlock title,status,filename,amount,percent,rate,remaining,path;
        readonly Grid entry;
        readonly StackPanel metrics;
        readonly ProgressBar bar;
        readonly DispatcherTimer timer;
        readonly DispatcherTimer attention=new DispatcherTimer{Interval=TimeSpan.FromSeconds(2)};
        readonly TaskbarItemInfo taskbar=new TaskbarItemInfo();
        readonly Brush muted;
        readonly Brush accent=new SolidColorBrush(Color.FromRgb(33,89,214));
        readonly Brush success=new SolidColorBrush(Color.FromRgb(0,121,108));
        readonly Brush error=new SolidColorBrush(Color.FromRgb(162,54,33));
        const string Explanation="默认走专线。支持的公开大文件可直连镜像并核验 SHA-256。";
        const string SaveCaption="选择位置并下载";

        static TextBlock Label(string id,double size,bool bold)
        {
            var text=new TextBlock {FontSize=size,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,
                TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
            AutomationProperties.SetAutomationId(text,id);
            return text;
        }
        static Grid Pair(TextBlock left,TextBlock right,double top)
        {
            var grid=new Grid {Margin=new Thickness(0,top,0,0)};
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            right.Margin=new Thickness(8,0,0,0);
            Grid.SetColumn(right,1);
            grid.Children.Add(left);grid.Children.Add(right);
            return grid;
        }
        static Button MakeButton(string id,string caption)
        {
            var result=new Button{Content=caption,MinHeight=44,MinWidth=72,Margin=new Thickness(4,0,4,4)};
            AutomationProperties.SetAutomationId(result,id);
            return result;
        }
        internal DownloadPane(Window owner,DownloadPlan plan)
        {
            var surface=(Brush)owner.FindResource("Surface");
            muted=(Brush)owner.FindResource("Muted");
            var sheet=new StackPanel {Background=surface};
            var scroll=new ScrollViewer {Content=sheet,Background=surface,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Focusable=false};
            // Edge may be foreground while the main helper is minimized or hidden in the tray.
            Window=new Window {
                Title="专线助手 · 下载",Content=scroll,Icon=owner.Icon,ShowInTaskbar=true,TaskbarItemInfo=taskbar,
                Width=Math.Min(554,SystemParameters.WorkArea.Width),MinWidth=350,MinHeight=250,
                MaxHeight=SystemParameters.WorkArea.Height-24,SizeToContent=SizeToContent.Height,
                WindowStartupLocation=WindowStartupLocation.CenterScreen,ResizeMode=ResizeMode.CanResize,
                Background=surface,Foreground=(Brush)owner.FindResource("Ink"),Language=owner.Language,
                FontFamily=owner.FontFamily,FontSize=owner.FontSize,UseLayoutRounding=true
            };
            Window.Resources.MergedDictionaries.Add(owner.Resources);
            var body=new StackPanel {Margin=new Thickness(24,20,24,20)};
            sheet.Children.Add(new Border{Background=Brushes.White,Child=body});
            title=Label("DownloadTitle",21,true);
            title.Text=plan==null?"下载公开文件":"已接收下载请求";
            body.Children.Add(title);
            filename=Label("DownloadFilename",15,true);
            filename.Margin=new Thickness(0,10,0,0);
            filename.Visibility=plan==null?Visibility.Collapsed:Visibility.Visible;
            filename.Text=plan==null?"":plan.FileName;
            body.Children.Add(filename);
            entry=new Grid {Margin=new Thickness(0,14,0,0)};
            Input=new TextBox {Text=plan==null?"":plan.Origin.AbsoluteUri,MinHeight=64,MaxHeight=100,Padding=new Thickness(7,6,7,6),
                TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,FontSize=14,
                VerticalContentAlignment=VerticalAlignment.Top};
            AutomationProperties.SetAutomationId(Input,"DownloadLink");
            AutomationProperties.SetName(Input,"公开文件 HTTPS 链接");
            var hint=new TextBlock {Text="粘贴公开文件的 HTTPS 链接",IsHitTestVisible=false,Foreground=muted,
                Margin=new Thickness(16,11,16,0),FontSize=14,Visibility=plan==null?Visibility.Visible:Visibility.Collapsed};
            entry.Children.Add(Input);entry.Children.Add(hint);body.Children.Add(entry);

            metrics=new StackPanel{Visibility=Visibility.Collapsed};
            percent=Label("DownloadPercent",28,true);percent.Foreground=accent;
            rate=Label("DownloadRate",17,true);
            metrics.Children.Add(Pair(percent,rate,12));
            bar=new ProgressBar{Minimum=0,Maximum=100,Height=8,BorderThickness=new Thickness(0),Foreground=accent,
                Background=(Brush)owner.FindResource("Line"),Margin=new Thickness(0,9,0,0)};
            AutomationProperties.SetAutomationId(bar,"DownloadProgress");
            AutomationProperties.SetName(bar,"文件下载进度");
            metrics.Children.Add(bar);
            amount=Label("DownloadBytes",14,false);amount.Foreground=muted;
            remaining=Label("DownloadTime",14,false);remaining.Foreground=muted;
            metrics.Children.Add(Pair(amount,remaining,9));
            body.Children.Add(metrics);
            path=Label("DownloadPath",13,false);path.Foreground=muted;
            path.Visibility=Visibility.Collapsed;path.Margin=new Thickness(0,12,0,0);
            body.Children.Add(path);
            status=Label("DownloadStatus",14,false);
            status.Text=Explanation;status.Foreground=muted;status.LineHeight=22;status.Margin=new Thickness(0,12,0,0);
            AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
            body.Children.Add(status);

            var actions=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(12,14,16,10)};
            Another=MakeButton("NewDownload","新建下载");Another.Visibility=Visibility.Collapsed;
            Another.Style=(Style)owner.FindResource("Quiet");
            secondary=MakeButton("CancelDownload","取消");
            Save=MakeButton("SaveDownload",SaveCaption);Save.IsDefault=true;
            Save.IsEnabled=plan!=null;Save.Style=(Style)owner.FindResource("Primary");
            actions.Children.Add(Another);actions.Children.Add(secondary);actions.Children.Add(Save);
            sheet.Children.Add(actions);
            timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(300)};
            timer.Tick+=delegate{Refresh();};
            Input.TextChanged+=delegate {
                hint.Visibility=Input.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
                Save.IsEnabled=!String.IsNullOrWhiteSpace(Input.Text);
                filename.Visibility=Visibility.Collapsed;title.Text="下载公开文件";
                status.Foreground=muted;status.Text=Explanation;
            };
            secondary.Click+=delegate {
                if(Finished) {
                    try {Clipboard.SetText(Destination);secondary.Content="已复制";}
                    catch(Exception){status.Foreground=error;status.Text="剪贴板暂不可用，请稍后再试。";}
                } else if(Running) {
                    secondary.IsEnabled=false;secondary.Content="正在取消";
                    Cancel.Cancel();
                } else Window.Close();
            };
            Window.PreviewKeyDown+=delegate(object sender,KeyEventArgs e) {
                if(e.Key==Key.Escape) {
                    e.Handled=true;
                    if(Running)Window.WindowState=WindowState.Minimized;else Window.Close();
                }
            };
            Window.Loaded+=delegate{if(plan==null)Input.Focus();else Save.Focus();};
            attention.Tick+=delegate{attention.Stop();if(!Closed)Window.Topmost=false;};
            Window.Closed+=delegate{Closed=true;timer.Stop();attention.Stop();Cancel.Cancel();if(!Running)Cancel.Dispose();};
        }
        [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr owner);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern bool FlashWindow(IntPtr window,bool invert);
        internal void BringForward()
        {
            if(Closed)return;
            if(Window.WindowState==WindowState.Minimized)Window.WindowState=WindowState.Normal;
            if(!Window.IsVisible) Window.Show();
            var handle=new WindowInteropHelper(Window).Handle;
            if(Choosing) {
                SetForegroundWindow(GetLastActivePopup(handle));
                return;
            }
            attention.Stop();
            Window.Topmost=true;
            if(Window.Activate())Window.Topmost=false;
            else {
                // When Windows refuses focus, keep the request visible briefly, then relinquish topmost.
                attention.Start();FlashWindow(handle,true);
            }
        }
        internal bool Matches(DownloadPlan plan)
        {
            if(Closed || Finished)return false;
            if(plan==null)return true;
            try {return DownloadPlan.FromLink(Input.Text.Trim()).Origin.AbsoluteUri==plan.Origin.AbsoluteUri;}
            catch(ArgumentException){return false;}
        }

        static string Units(double count)
        {
            string[] units={"B","KiB","MiB","GiB","TiB"};int unit=0;
            while(count>=1024 && unit<units.Length-1){count/=1024;unit++;}
            return count.ToString(unit==0?"0":count>=100?"0.0":"0.##")+" "+units[unit];
        }
        static string Eta(long seconds)
        {
            if(seconds>=86400)return "约 "+Math.Ceiling(seconds/86400d)+" 天";
            if(seconds>=3600)return "约 "+seconds/3600+" 小时 "+seconds/60%60+" 分";
            if(seconds>=60)return "约 "+seconds/60+" 分 "+seconds%60+" 秒";
            return "约 "+Math.Max(1,seconds)+" 秒";
        }
        internal void Begin(string destination)
        {
            Cancel.Dispose();Cancel=new CancellationTokenSource();Meter=new DownloadMeter();
            Running=true;Destination=destination;
            entry.Visibility=Visibility.Collapsed;metrics.Visibility=Visibility.Visible;
            filename.Text=Path.GetFileName(destination);filename.Visibility=Visibility.Visible;
            title.Text="正在下载";status.Foreground=muted;
            Save.Content="后台下载";Save.IsDefault=false;
            secondary.Content="取消下载";Another.Visibility=Visibility.Visible;
            Refresh();timer.Start();
        }
        internal void Refresh()
        {
            var r=Meter.Sample();
            bool done=r.Stage=="complete",waiting=r.Stage=="preparing" || r.Stage=="connecting";
            string label=r.Percent.HasValue?r.Percent.Value.ToString("0.#")+"%":waiting?"准备中":Units(r.Bytes);
            percent.Text=label;
            rate.Text=waiting?"正在连接":(done?"平均 ":"")+Units(r.Rate)+"/s";
            amount.Text=waiting?"正在确认文件大小":r.Total>=0?Units(r.Bytes)+" / "+Units(r.Total):done?Units(r.Bytes):"已下载";
            remaining.Text=done?"已保存":r.SecondsLeft.HasValue?Eta(r.SecondsLeft.Value):
                waiting?"":r.Stage!="transfer"?"正在核对":r.Total<0?"总大小未知":"正在估算";
            bar.Visibility=r.Percent.HasValue?Visibility.Visible:Visibility.Collapsed;
            bar.Value=r.Percent??0;
            taskbar.ProgressState=r.Percent.HasValue?TaskbarItemProgressState.Normal:
                SystemParameters.ClientAreaAnimation?TaskbarItemProgressState.Indeterminate:TaskbarItemProgressState.None;
            taskbar.ProgressValue=bar.Value/100;
            Window.Title="专线助手 · 下载  "+label+"  "+filename.Text;
            status.Text=!done && Cancel.IsCancellationRequested?"正在取消下载…":r.Message;
        }
        internal void Complete()
        {
            timer.Stop();Refresh();Finished=true;Running=false;
            title.Text="下载完成";status.Foreground=success;bar.Foreground=success;percent.Foreground=success;
            if(Window.WindowState==WindowState.Minimized)FlashWindow(new WindowInteropHelper(Window).Handle,true);
            path.Text=Destination;path.Visibility=Visibility.Visible;
            secondary.Content="复制路径";secondary.IsEnabled=true;
            Save.Content="完成";Save.IsDefault=true;
            if(Window.IsActive) Save.Focus();
        }
        internal void Failed(string message)
        {
            timer.Stop();Running=false;
            metrics.Visibility=Visibility.Collapsed;
            entry.Visibility=Visibility.Visible;
            taskbar.ProgressState=TaskbarItemProgressState.None;
            title.Text="下载公开文件";Window.Title="专线助手 · 下载";
            status.Foreground=error;status.Text=message;
            secondary.IsEnabled=true;secondary.Content="关闭";
            Save.Content=SaveCaption;Save.IsDefault=true;Save.IsEnabled=!String.IsNullOrWhiteSpace(Input.Text);
            Another.Visibility=Visibility.Collapsed;
        }
    }

    internal sealed partial class Controller
    {
        readonly List<DownloadPane> downloadPanes=new List<DownloadPane>();
        readonly Forms.ToolStripMenuItem downloadItem;

        bool DownloadsActive {get{return downloadPanes.Any(p=>p.Running || p.Choosing) ||
            (tun is GlobalTun && ((GlobalTun)tun).HasCommandDownload);}}
        bool ConfirmDownloadStop(string action)
        {
            var owner=downloadPanes.LastOrDefault(p=>p.Window.IsActive);
            var window=owner!=null?owner.Window:view.Window;
            string message=action+"会取消未完成的下载，包括 Harness 提交的任务，并关闭托管应用。要继续吗？";
            return (window.IsVisible && window.WindowState!=WindowState.Minimized?
                MessageBox.Show(window,message,action,MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel):
                MessageBox.Show(message,action,MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel))==MessageBoxResult.OK;
        }
        void OpenDownload(){PresentDownload(null);}
        bool PresentDownload(DownloadPlan plan,bool create=false)
        {
            if(exiting || closed)return false;
            var current=create?null:downloadPanes.LastOrDefault(p=>p.Matches(plan));
            if(!create && current==null && plan==null)
                current=downloadPanes.LastOrDefault(p=>p.Finished && !p.Closed && p.Window.WindowState==WindowState.Minimized);
            if(current!=null) {current.BringForward();return true;}
            if(!TunReady) {
                if(plan==null) view.SetBrowserStatus("下载通道暂不可用，请等待专线就绪。",true);
                return false;
            }
            var pane=new DownloadPane(view.Window,plan);
            var window=pane.Window;
            pane.Another.Click+=delegate{PresentDownload(null,true);};
            pane.Save.Click+=delegate {
                if(pane.Choosing || pane.Closed)return;
                if(pane.Finished){window.Close();return;}
                if(pane.Running){window.WindowState=WindowState.Minimized;return;}
                pane.Work=RunDownload(pane);
            };
            window.Closed+=async delegate{
                try {await pane.Work;}finally{downloadPanes.Remove(pane);}
            };
            downloadPanes.Add(pane);
            try {pane.BringForward();return window.IsVisible;}
            catch {downloadPanes.Remove(pane);if(!pane.Closed)window.Close();throw;}
        }
        async Task RunDownload(DownloadPane pane)
        {
            try {
                if(!TunReady)throw new IOException("专线尚未就绪，请先开启服务。");
                var active=tun;
                var plan=DownloadPlan.FromLink(pane.Input.Text.Trim());
                var other=downloadPanes.FirstOrDefault(p=>p!=pane && p.Running && p.Matches(plan));
                if(other!=null){other.BringForward();return;}
                var save=new Microsoft.Win32.SaveFileDialog {FileName=plan.FileName,OverwritePrompt=true,AddExtension=false};
                pane.Choosing=true;
                try {if(save.ShowDialog(pane.Window)!=true)return;}
                finally {pane.Choosing=false;}
                if(pane.Closed)return;
                if(!TunReady || active!=tun)throw new IOException("专线已切换，请重新确认下载。");
                bool replace=File.Exists(save.FileName);
                pane.Begin(save.FileName);
                using(var stop=CancellationTokenSource.CreateLinkedTokenSource(pane.Cancel.Token,shutdown.Token,
                    tunWork==null?CancellationToken.None:tunWork.Token))
                {
                    var session=active as GlobalTun;
                    if(session!=null) {
                        await DirectDownload.Fetch(plan,save.FileName,stop.Token,pane.Meter,session.OriginProxy,session.ArtifactProxy,null,replace);
                    } else {
                        int self;using(var process=System.Diagnostics.Process.GetCurrentProcess())self=process.Id;
                        using(var line=BorrowTun())
                        using(var relay=new Relay(line.Upstream,pid=>pid==self))
                            await DirectDownload.Fetch(plan,save.FileName,stop.Token,pane.Meter,relay.Endpoint,null,null,replace);
                    }
                }
                if(!pane.Closed)pane.Complete();
            }
            catch(Exception e){
                if(!pane.Closed)pane.Failed(pane.Cancel.IsCancellationRequested || e is OperationCanceledException?
                    "下载已取消，未完成的文件不会替换目标文件。":
                    e is System.Net.WebException?"下载失败，请核对链接和专线状态后重试。":e.GetBaseException().Message);
            }
            finally {if(pane.Closed && pane.Running)pane.Cancel.Dispose();}
        }
        async Task DrainDownloads()
        {
            var session=tun as GlobalTun;
            if(session!=null)session.StopCommandDownloads();
            var pending=downloadPanes.ToArray();
            foreach(var pane in pending)if(!pane.Closed)pane.Window.Close();
            await Task.WhenAll(pending.Select(p=>p.Work));
        }
    }
}
