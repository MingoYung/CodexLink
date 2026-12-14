using System;
using System.IO;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace CodexLink
{
    internal enum ConnectionMode { Normal,Smart,Tun }
    public sealed class ShellView
    {
        public Window Window { get; private set; }
        public event Action TestRequested, LaunchRequested, ModelRequested, HideRequested, ExitRequested, SaveRequested, BrowseRequested, ImportRequested, RepairRequested;
        public event Action ImportCachedRequested, TrafficRequested, NodeSyncRequested, TunRequested, DownloadRequested, EdgeRequested;
        public event Action ProviderLoginRequested, ProviderVaultRequested, ProviderRotateRequested;
        public event Action<bool> ProviderEnabledRequested;
        public event Action AntigravityRequested, AdaptRequested;
        internal event Action<bool,bool> WindowPreferencesChanged;
        bool updatingWindowPreferences;
        bool canOpenSettings=true;
        internal event Action<ConnectionMode> ModeSelected;
        static readonly string[] modeControls={"ModeNormal","ModeSmart","ModeTun"};
        ConnectionMode selectedMode=ConnectionMode.Tun;
        bool reflectingMode;
        private readonly TextBlock[] values = new TextBlock[4];
        private readonly TextBlock processCount = new TextBlock();
        private string displayedProcesses;
        private string savedPath = "";
        private bool savedRegular = true;
        bool savedUnproxied;

        private bool savingDraft;
        private bool syncingProviderControls;
        private bool providerVaultAction;
        private bool routeConnected, testing, probeMoving;
        private readonly Storyboard probeMotion;
        private readonly RouteRibbon ribbon = new RouteRibbon();

        public ShellView()
        {
            using (Stream stream = typeof(ShellView).Assembly.GetManifestResourceStream("Shell.xaml"))
            {
                if (stream == null) throw new FileNotFoundException("缺少内置界面资源 Shell.xaml。");
                Window = (Window)XamlReader.Load(stream);
            }
            Get<Grid>("Diagram").Background=RouteRibbon.Field();
            WireModes();
            WireFeedback();
            probeMotion = (Storyboard)Window.FindResource("ProbeMotion");
            Window.RegisterName("WireBundle",ribbon);
            var wires = Get<Grid>("ProbeWires");
            wires.Children.Add(ribbon);
            ribbon.MotionSettled += UpdateProbeMotion;
            wires.IsVisibleChanged += delegate { UpdateProbeMotion(); };
            wires.IsEnabledChanged += delegate { UpdateProbeMotion(); };
            Get<ScrollViewer>("Scroller").ScrollChanged += delegate { UpdateProbeMotion(); };
            Window.StateChanged += delegate { UpdateProbeMotion(); };
            Window.Closed += delegate
            {
                ribbon.MotionSettled -= UpdateProbeMotion;
                probeMotion.Remove(Window);
            };
            Wire("Tun", delegate { Raise(TunRequested); });
            Wire("DirectDownload", delegate { Raise(DownloadRequested); });
            Wire("DirectEdge", delegate { Raise(EdgeRequested); });
            Wire("Test", delegate { Raise(TestRequested); });
            WireStatusDetails();
            Wire("Launch", delegate { Raise(LaunchRequested); });
            Wire("Model", delegate { Raise(ModelRequested); });
            Wire("Repair", delegate { Raise(RepairRequested); });
            Wire("Hide", delegate { Raise(HideRequested); });
            Wire("Exit", delegate { Raise(ExitRequested); });
            RoutedEventHandler windowPreferenceChanged=delegate
            {
                if(updatingWindowPreferences || WindowPreferencesChanged==null) return;
                WindowPreferencesChanged(Get<CheckBox>("HideAfterLaunch").IsChecked==true,
                    Get<CheckBox>("QuitWithApps").IsChecked==true);
            };
            foreach(string name in new[]{"HideAfterLaunch","QuitWithApps"})
            {
                var box=Get<CheckBox>(name);
                box.Checked+=windowPreferenceChanged;
                box.Unchecked+=windowPreferenceChanged;
            }
            Wire("Browse", delegate { Raise(BrowseRequested); });
            Wire("Import", delegate { Raise(ImportRequested); });
            Wire("ImportCached", delegate { Raise(ImportCachedRequested); });
            Wire("SyncNode", delegate { Raise(NodeSyncRequested); });
            Wire("ProviderSync", delegate { Raise(NodeSyncRequested); });
            Wire("ProviderRotate", delegate { Raise(ProviderRotateRequested); });
            Wire("ProviderLogin", delegate { Raise(ProviderLoginRequested); });
            Wire("ProviderVault", delegate { Raise(ProviderVaultRequested); });
            Wire("ProviderBannerLogin", delegate { Raise(providerVaultAction?ProviderVaultRequested:ProviderLoginRequested); });
            var providerEnabled=Get<CheckBox>("ProviderEnabled");
            RoutedEventHandler providerChanged=delegate
            {
                var handler=ProviderEnabledRequested;
                if(!syncingProviderControls && handler!=null) handler(providerEnabled.IsChecked==true);
            };
            providerEnabled.Checked+=providerChanged;
            providerEnabled.Unchecked+=providerChanged;
            Wire("Traffic", delegate { Raise(TrafficRequested); });
            Wire("Antigravity", delegate { Raise(AntigravityRequested); });
            Wire("AdaptPlugins", delegate { Raise(AdaptRequested); });
            Get<PasswordBox>("ProxyInput").PasswordChanged += delegate { ClearImportedDraft(); };
            Wire("Save", delegate
            {
                savingDraft = true;
                try { Raise(SaveRequested); }
                finally { savingDraft = false; }
            });
            Wire("Settings", delegate
            {
                if (InSettings) Discard();
                else ShowSettings();
            });
            Wire("Cancel", Discard);
            Window.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && InSettings)
                {
                    e.Handled=true;
                    var save=Get<Button>("Save");
                    if(save.IsEnabled && !savingDraft && !e.IsRepeat)
                        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if(e.Key==Key.OemComma && Keyboard.Modifiers==ModifierKeys.Control && !InSettings)
                {
                    e.Handled=true; ShowSettings();
                }
                else if(e.Key==Key.F1 && Keyboard.Modifiers==ModifierKeys.None && !e.IsRepeat && Get<Button>("Repair").IsEnabled)
                {
                    e.Handled=true; Raise(RepairRequested);
                }
                else if (e.Key == Key.Escape && InSettings)
                {
                    e.Handled = true;
                    Discard();
                }
                else if (!InSettings && (e.Key == Key.PageUp || e.Key == Key.PageDown) &&
                    !Get<ScrollViewer>("ManagedProcessScroll").IsKeyboardFocusWithin)
                {
                    var page = Get<ScrollViewer>("Scroller");
                    if (page.ScrollableHeight > 0)
                    {
                        if (e.Key == Key.PageDown) page.PageDown(); else page.PageUp();
                        e.Handled = true;
                    }
                }
            };
            Window.SizeChanged += delegate { Adapt(); };
            Window.IsVisibleChanged += delegate { if (!Window.IsVisible && InSettings) Discard(); };

            var area = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, area.Width);
            Window.Height = Math.Min(Window.Height, area.Height);
            ConfigureRecords();
            SetSettings("", "");
            SetRuntime("等待转发", "暂无托管进程", "暂无失败记录");
        }

        public string ProxyDraft { get { return Get<PasswordBox>("ProxyInput").Password.Trim(); } }
        public string ImportedDraft { get; private set; }

        public void SetImportedDraft(string name)
        {
            Get<PasswordBox>("ProxyInput").Clear();
            ImportedDraft = name ?? "";
            var label = Get<TextBlock>("DraftNode");
            label.Text = "待保存　" + ImportedDraft;
            label.Visibility = ImportedDraft.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("SettingsFeedback").Visibility = Visibility.Collapsed;
        }

        private void ClearImportedDraft()
        {
            ImportedDraft = "";
            var label = Get<TextBlock>("DraftNode");
            label.Text = "";
            label.Visibility = Visibility.Collapsed;
        }

        private sealed class PickerOption
        {
            public int Index { get; set; }
            public string Label { get; set; }
        }

        public int? PickNode(string[] candidateLabels, int suggested = -1)
        {
            if (candidateLabels == null || candidateLabels.Length == 0) return null;
            var layout = (Grid)((DataTemplate)Window.FindResource("PickerLayout")).LoadContent();
            var picker = new Window {
                Title = "从 Clash 配置选取节点", Owner = Window, Content = layout,
                Width = Math.Min(500, Math.Max(340, Window.ActualWidth - 24)),
                Height = Math.Min(470, Math.Max(330, Window.ActualHeight - 20)),
                MinWidth = 315, MinHeight = 285, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = Window.FontFamily,
                FontSize = Window.FontSize, Background = (Brush)Window.FindResource("Surface"),
                Foreground = (Brush)Window.FindResource("Ink"), UseLayoutRounding = true
            };
            picker.Resources.MergedDictionaries.Add(Window.Resources);
            var query = (TextBox)layout.FindName("Query");
            var hint = (TextBlock)layout.FindName("QueryHint");
            var empty = (TextBlock)layout.FindName("EmptySearch");
            var nodes = (ListBox)layout.FindName("Nodes");
            var accept = (Button)layout.FindName("AcceptPicker");
            var options = new List<PickerOption>();
            for (int i = 0; i < candidateLabels.Length; i++)
                options.Add(new PickerOption { Index = i, Label = candidateLabels[i] ?? "" });
            var filtered = new ListCollectionView(options);
            filtered.Filter = x => ((PickerOption)x).Label.IndexOf(query.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;
            nodes.ItemsSource = filtered;
            var count=(TextBlock)layout.FindName("MatchCount");
            count.Text=options.Count+" 个节点";
            query.TextChanged += delegate
            {
                filtered.Refresh();
                count.Text=filtered.Count+" / "+options.Count;
                accept.IsEnabled=nodes.SelectedItem!=null;
                hint.Visibility = query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                empty.Visibility = filtered.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            };
            query.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.Down || filtered.IsEmpty) return;
                nodes.SelectedIndex = 0;
                nodes.ScrollIntoView(nodes.SelectedItem);
                nodes.UpdateLayout();
                var first = (ListBoxItem)nodes.ItemContainerGenerator.ContainerFromIndex(0);
                if (first != null) first.Focus();
                e.Handled = true;
            };
            nodes.SelectionChanged += delegate { accept.IsEnabled = nodes.SelectedItem != null; };
            if (suggested >= 0 && suggested < options.Count) nodes.SelectedItem = options[suggested];
            nodes.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e)
            {
                if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject &&
                    ItemsControl.ContainerFromElement(nodes, (DependencyObject)e.OriginalSource) is ListBoxItem)
                    picker.DialogResult = true;
            };
            accept.Click += delegate { if (nodes.SelectedItem != null) picker.DialogResult = true; };
            ((Button)layout.FindName("DismissPicker")).Click += delegate { picker.DialogResult = false; };
            picker.ContentRendered += delegate
            {
                if (nodes.SelectedItem != null) nodes.ScrollIntoView(nodes.SelectedItem);
                query.Focus();
            };
            if (picker.ShowDialog() != true || nodes.SelectedItem == null) return null;
            return ((PickerOption)nodes.SelectedItem).Index;
        }
        public string AppPath
        {
            get { return Get<TextBox>("PathInput").Text.Trim(); }
            set { Get<TextBox>("PathInput").Text = value ?? ""; }
        }

        public bool UseRegularData { get { return Get<CheckBox>("UseRegularData").IsChecked == true; } }

        internal void SetWindowPreferences(bool hideAfterLaunch,bool quitWithApps,string error="")
        {
            updatingWindowPreferences=true;
            try
            {
                Get<CheckBox>("HideAfterLaunch").IsChecked=hideAfterLaunch;
                Get<CheckBox>("QuitWithApps").IsChecked=quitWithApps;
                string detail=quitWithApps ? "关闭受管应用、代理服务和助手。" : "关闭受管应用和代理服务，返回助手。";
                var exit=Get<Button>("Exit");
                exit.ToolTip=detail;
                System.Windows.Automation.AutomationProperties.SetHelpText(exit,detail);
                var feedback=Get<TextBlock>("WindowPrefsError");
                feedback.Text=error;
                feedback.Visibility=String.IsNullOrEmpty(error)?Visibility.Collapsed:Visibility.Visible;
            }
            finally { updatingWindowPreferences=false; }
        }

        internal void SetSettingsAccess(bool available)
        {
            canOpenSettings=available;
            Get<Button>("Settings").IsEnabled=available || InSettings;
            Get<CheckBox>("HideAfterLaunch").IsEnabled=available;
            Get<CheckBox>("QuitWithApps").IsEnabled=available;
        }

        internal bool AllowUnproxied {get{return Get<CheckBox>("AllowUnproxied").IsChecked==true;}}
        public void SetSettings(string maskedProxy, string appPath, bool useRegular = true,bool allowUnproxied=false)
        {
            savedPath = appPath ?? "";
            savedRegular = useRegular;
            savedUnproxied=allowUnproxied;
            Get<CheckBox>("AllowUnproxied").IsChecked=savedUnproxied;
            Get<CheckBox>("UseRegularData").IsChecked = savedRegular;
            AppPath = savedPath;
            SetRouteLabel(maskedProxy);
            Get<PasswordBox>("ProxyInput").Clear();
            ClearImportedDraft();
            if (InSettings) Navigate(false);
        }

        internal void SetRouteLabel(string label)
        {
            var display = String.IsNullOrWhiteSpace(label) ? "尚未设置" : label;
            SetValue(0, display);
            Get<TextBlock>("SavedProxy").Text = display;
        }

        internal void SetNodeSync(bool available,bool bound,bool usesProvider)
        {
            var action=Get<Button>("SyncNode");
            action.Visibility=usesProvider?Visibility.Collapsed:Visibility.Visible;
            action.IsEnabled=available && bound;
            var ports=Get<WrapPanel>("PortActions");
            var next=usesProvider?Visibility.Visible:Visibility.Collapsed;
            if(ports.Visibility!=next) {ports.Visibility=next;Adapt();}
            Get<Button>("ProviderSync").IsEnabled=available && bound;
            action.ToolTip=bound ? "从已绑定的 Clash 缓存同步固定出口节点，验证通过后自动保存。" :
                "请在设置中从 Clash 缓存重新导入带固定出口 IP 的节点。";
        }

        internal void SetProviderRotation(bool available,string note)
        {
            var action=Get<Button>("ProviderRotate");
            action.IsEnabled=available;
            action.ToolTip=note;
        }

        internal void SetProviderControls(bool applicable,bool enabled,bool edit)
        {
            Get<StackPanel>("ProviderControls").Visibility=applicable?Visibility.Visible:Visibility.Collapsed;
            var toggle=Get<CheckBox>("ProviderEnabled");
            syncingProviderControls=true;
            try {toggle.IsChecked=enabled;}
            finally {syncingProviderControls=false;}
            toggle.IsEnabled=edit;
            Get<Button>("ProviderLogin").IsEnabled=edit;
            Get<Button>("ProviderVault").IsEnabled=edit;
        }

        internal void SetProviderProgress(string status,string countdown,bool login,bool available,bool vault=false)
        {
            var description=Get<TextBlock>("ProviderStatus");
            if(description.Text!=status) description.Text=status;
            var clock=Get<TextBlock>("ProviderCountdown");
            if(clock.Text!=countdown) clock.Text=countdown;
            clock.Visibility=countdown.Length!=0?Visibility.Visible:Visibility.Collapsed;
            var action=Get<Button>("ProviderBannerLogin");
            providerVaultAction=vault;
            action.Content=vault?"授权保险库":"登录官网";
            action.Visibility=login?Visibility.Visible:Visibility.Collapsed;
            action.IsEnabled=available;
            Get<Border>("ProviderBanner").Visibility=status.Length!=0 || countdown.Length!=0 || login
                ?Visibility.Visible:Visibility.Collapsed;
        }

        public void SetLaunchReady(bool ready)
        {
            string label = ready ? "启动 Codex" : "设置线路";
            Get<TextBlock>("LaunchCaption").Text = label;
            System.Windows.Automation.AutomationProperties.SetName(Get<Button>("Launch"), label);
        }

        public void SetBrowserAction(string name,string text,string tooltip,bool enabled)
        {
            var button = Get<Button>(name);
            button.Content = text;
            if(name=="Antigravity")
            {
                System.Windows.Automation.AutomationProperties.SetName(button,text);
                button.FontSize=text=="启动 Antigravity" ? 14 : 15;
            }
            button.ToolTip = tooltip;
            button.IsEnabled = enabled;
        }

        public void SetChromeStatus(string message,bool error)
        {
            var status = Get<TextBlock>("ChromeAccountStatus");
            status.Text = message;
            status.Foreground = error ? BrushOf("#963B34") : (Brush)Window.FindResource("Muted");
            status.Visibility = String.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void SetAdapterEnabled(bool enabled)
        { Get<Button>("AdaptPlugins").IsEnabled=enabled; }

        internal void SetAdaptation(string label,string details,bool attention)
        {
            var state=Get<TextBlock>("AdaptState");
            state.Text=label;
            state.Foreground=attention ? BrushOf("#90521F") : (Brush)Window.FindResource("Muted");
            state.ToolTip=details;
            var button=Get<Button>("AdaptPlugins");
            button.ToolTip=details+"\n点击复查插件、Antigravity 登录回跳和桌面入口。";
            System.Windows.Automation.AutomationProperties.SetHelpText(button,details);
        }

        public void SetBrowserStatus(string text,bool error)
        {
            var status = Get<TextBlock>("BrowserStatus");
            status.Text = text;
            status.Foreground = error ? BrushOf("#963B34") : (Brush)Window.FindResource("Muted");
            status.Visibility = String.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetSystemProxyNotice(bool active,string message=null)
        {
            var notice = Get<TextBlock>("SystemProxyNotice");
            notice.Text = active ? (message??"Windows 系统代理已开启，其他应用的流量仍可能计入套餐。") : "";
            notice.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetStatus(string title, string detail, string tone)
        {
            if (InSettings)
            {
                var feedback = Get<TextBlock>("SettingsFeedback");
                feedback.Foreground = BrushOf(tone == "error" ? "#963B34" : "#405367");
                feedback.Text = title + "　" + detail;
                feedback.Visibility = Visibility.Visible;
            }
            // A rejected edit concerns only the uncommitted settings form.
            if (InSettings && savingDraft) return;
            var heading = Get<TextBlock>("StateTitle");
            var changed = heading.Text != (title ?? "");
            heading.Text = title ?? "";
            heading.Foreground = BrushOf(tone=="error" ? "#FFCEB7" : "#FFFFFF");
            if (changed && heading.IsVisible && SystemParameters.ClientAreaAnimation)
            {
                var settle = new DoubleAnimation(.76, 1, TimeSpan.FromMilliseconds(160));
                settle.EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut };
                settle.FillBehavior = FillBehavior.Stop;
                heading.BeginAnimation(UIElement.OpacityProperty, settle);
            }
            // Keep the summary on the same baseline throughout a probe. Full text
            // remains available to assistive technology, the popup and copy/paste.
            var message = detail ?? "";
            var line = Get<TextBlock>("StateDetail");
            int split = message.IndexOfAny(new[]{'\r','\n'});
            string summary = split < 0 ? message : message.Substring(0,split);
            if (split >= 0 && message.EndsWith("本次使用临时线路，代理服务已关闭。",StringComparison.Ordinal))
                summary += " 临时线路已关闭。";
            var full = Get<TextBox>("StatusFull");
            if (full.Text != message || changed)
            {
                Get<System.Windows.Controls.Primitives.Popup>("StatusPopup").IsOpen = false;
                full.Text = message;
                full.Select(0,0);
                full.ScrollToHome();
            }
            line.Text = summary;
            System.Windows.Automation.AutomationProperties.SetName(line,message);
            Get<TextBlock>("StatusCaption").Text = heading.Text;
            RefreshStatusDisclosure();
        }

        void RefreshStatusDisclosure()
        {
            var row = Get<Grid>("DetailRow");
            var line = Get<TextBlock>("StateDetail");
            var full = Get<TextBox>("StatusFull").Text;
            // Always measure against the entire row, never the remaining space
            // beside a visible button. This avoids hysteresis while resizing.
            bool more = full != line.Text;
            if (!more && row.ActualWidth > 0)
            {
                var measure = new TextBlock { Text=line.Text,FontFamily=line.FontFamily,
                    FontSize=line.FontSize,FontWeight=line.FontWeight,TextWrapping=TextWrapping.NoWrap };
                TextOptions.SetTextFormattingMode(measure,TextOptions.GetTextFormattingMode(line));
                measure.Measure(new Size(Double.PositiveInfinity,Double.PositiveInfinity));
                more = measure.DesiredSize.Width > row.ActualWidth - 2;
            }
            Get<Button>("StatusMore").Visibility = more ? Visibility.Visible : Visibility.Collapsed;
            line.ToolTip = more ? full : null;
        }

        void WireStatusDetails()
        {
            var popup = Get<System.Windows.Controls.Primitives.Popup>("StatusPopup");
            var row = Get<Grid>("DetailRow");
            var more = Get<Button>("StatusMore");
            var card = Get<Border>("StatusCard");
            var full = Get<TextBox>("StatusFull");
            Action dismiss = delegate { popup.IsOpen=false; if(more.IsVisible) more.Focus(); };
            Wire("StatusMore",delegate {
                card.Width=Math.Min(466,Math.Max(242,row.ActualWidth-12));
                full.MaxHeight=Math.Min(218,Math.Max(96,Window.ActualHeight*.34));
                popup.HorizontalOffset=row.ActualWidth-card.Width-6;
                popup.IsOpen=true;
            });
            Wire("StatusClose",dismiss);
            KeyboardNavigation.SetTabNavigation(card,KeyboardNavigationMode.Cycle);
            popup.Opened+=delegate { full.Focus(); full.Select(0,0); full.ScrollToHome(); };
            card.PreviewKeyDown+=delegate(object sender,KeyEventArgs e) {
                if(e.Key==Key.Escape) { e.Handled=true; dismiss(); }
            };
            row.SizeChanged+=delegate { popup.IsOpen=false; RefreshStatusDisclosure(); };
            row.IsVisibleChanged+=delegate { if(!row.IsVisible) popup.IsOpen=false; };
            Window.LocationChanged+=delegate { popup.IsOpen=false; };
            Window.Deactivated+=delegate { popup.IsOpen=false; };
        }

        void SetServiceIndicator(bool on,bool changing,bool locked)
        {
            string dot = changing ? "#326489" : locked ? "#9B4239" : on ? "#176A59" : "#4F6677";
            string halo = changing ? "#C7DEEF" : locked ? "#EFD3CB" : on ? "#B7DDD3" : "#C7D5DE";
            Get<Ellipse>("Dot").Fill = BrushOf(dot);
            Get<Ellipse>("DotHalo").Fill = BrushOf(halo);
        }

        public void SetActions(bool test, bool launch, bool edit)
        {
            SetActions(test,launch,edit,true);
        }

        internal void SetActions(bool test, bool launch, bool edit, bool exit)
        {
            Get<Button>("Exit").IsEnabled = exit;
            Get<Button>("Test").IsEnabled = test;
            Get<Button>("Model").IsEnabled = test;
            Get<Button>("Launch").IsEnabled = launch;
            SetSettingsAccess(edit || test || launch);
            Get<Button>("Save").IsEnabled = edit;
            Get<Button>("Browse").IsEnabled = edit;
            Get<Button>("Import").IsEnabled = edit;
            Get<Button>("ImportCached").IsEnabled = edit;
            Get<CheckBox>("UseRegularData").IsEnabled = edit;
            Get<CheckBox>("AllowUnproxied").IsEnabled=edit;
            Get<TextBox>("PathInput").IsEnabled = edit;
            Get<PasswordBox>("ProxyInput").IsEnabled = edit;

        }

        internal static string ModeName(ConnectionMode mode)
        {return mode==ConnectionMode.Tun?"TUN":mode==ConnectionMode.Smart?"智能":"常规";}
        bool UseMotion
        {
            get {return Window.IsVisible && Get<Grid>("ProbeWires").IsEnabled &&
                    SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;}
        }

        void WireFeedback()
        {
            foreach(var name in new[]{"HideAfterLaunch","QuitWithApps","UseRegularData","ProviderEnabled","AllowUnproxied"})
            {
                var box=Get<CheckBox>(name);
                RoutedEventHandler slide=delegate {
                    if(!UseMotion || !box.IsVisible || box.Template==null) return;
                    var thumb=box.Template.FindName("SwitchThumb",box) as Ellipse;
                    if(thumb==null) return;
                    var offset=new TranslateTransform();
                    thumb.RenderTransform=offset;
                    var shift=new DoubleAnimation(box.IsChecked==true?-15:15,0,TimeSpan.FromMilliseconds(165)){
                        EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop};
                    offset.BeginAnimation(TranslateTransform.XProperty,shift);
                };
                box.Checked+=slide; box.Unchecked+=slide;
            }
            foreach(var name in new[]{"Tun","Test","Save","Launch","Antigravity","DirectEdge","DirectDownload"})
            {
                var button=Get<Button>(name);
                var offset=new TranslateTransform();
                button.RenderTransform=offset;
                Action settle=delegate {
                    double value=button.IsEnabled && button.IsMouseOver ? (button.IsPressed?1:-1) : 0;
                    double from=offset.Y;
                    offset.BeginAnimation(TranslateTransform.YProperty,null);
                    offset.Y=UseMotion?value:0;
                    if(UseMotion && from!=value)
                        offset.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(from,value,TimeSpan.FromMilliseconds(125)){
                            EasingFunction=new QuadraticEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop});
                };
                button.MouseEnter+=delegate {settle();};
                button.MouseLeave+=delegate {settle();};
                button.IsEnabledChanged+=delegate {settle();};
                button.IsMouseCaptureWithinChanged+=delegate {settle();};
            }
        }

        void WireModes()
        {
            for(int i=0;i<modeControls.Length;i++)
            {
                var mode=(ConnectionMode)i;
                Get<RadioButton>(modeControls[i]).Checked+=delegate
                {
                    selectedMode=mode;PositionMode(true);
                    var changed=ModeSelected;
                    if(!reflectingMode && changed!=null) changed(mode);
                };
            }
            var track=Get<Grid>("ModeTrack");
            track.SizeChanged+=delegate {PositionMode(false);};
            track.IsEnabledChanged+=delegate { if(!track.IsEnabled && track.IsMouseCaptured) track.ReleaseMouseCapture(); };
            Point press=new Point();
            bool pressed=false,dragging=false;
            track.PreviewMouseLeftButtonDown+=delegate(object sender,MouseButtonEventArgs e){press=e.GetPosition(track);pressed=true;};
            track.PreviewMouseMove+=delegate(object sender,MouseEventArgs e)
            {
                if(!pressed || e.LeftButton!=MouseButtonState.Pressed) return;
                var point=e.GetPosition(track);
                if(!dragging)
                {
                    if(Math.Abs(point.X-press.X)<SystemParameters.MinimumHorizontalDragDistance ||
                        Math.Abs(point.X-press.X)<=Math.Abs(point.Y-press.Y)) return;
                    dragging=Mouse.Capture(track);
                    if(!dragging) return;
                }
                var x=(TranslateTransform)Get<Border>("ModeHighlight").RenderTransform;
                x.BeginAnimation(TranslateTransform.XProperty,null);
                double width=track.ActualWidth/3;
                x.X=Math.Max(0,Math.Min(2*width,point.X-width/2));
                e.Handled=true;
            };
            track.PreviewMouseLeftButtonUp+=delegate(object sender,MouseButtonEventArgs e)
            {
                pressed=false;
                if(!dragging) return;
                int index=Math.Max(0,Math.Min(2,(int)Math.Floor(e.GetPosition(track).X/(track.ActualWidth/3))));
                dragging=false;track.ReleaseMouseCapture();
                var button=Get<RadioButton>(modeControls[index]);
                button.Focus();
                if(button.IsChecked==true)PositionMode(true);else button.IsChecked=true;
                e.Handled=true;
            };
            track.LostMouseCapture+=delegate(object sender,MouseEventArgs e)
            {
                if(dragging && e.OriginalSource==track){dragging=false;pressed=false;PositionMode(true);}
            };
            track.PreviewKeyDown+=delegate(object sender,KeyEventArgs e)
            {
                if (!track.IsEnabled) return;
                int next=(int)selectedMode;
                switch(e.Key)
                {
                    case Key.Left:next=(next+2)%3;break;
                    case Key.Right:next=(next+1)%3;break;
                    case Key.Home:next=0;break;
                    case Key.End:next=2;break;
                    default:return;
                }
                var button=Get<RadioButton>(modeControls[next]);
                button.Focus();button.IsChecked=true;e.Handled=true;
            };
        }
        void PositionMode(bool animate)
        {
            var plate=Get<Border>("ModeHighlight");
            var transform=(TranslateTransform)plate.RenderTransform;
            double width=Get<Grid>("ModeTrack").ActualWidth/3;
            if(width<=0) return;
            double from=transform.X,to=width*(int)selectedMode;
            plate.Width=width;
            transform.BeginAnimation(TranslateTransform.XProperty,null);
            transform.X=to;
            if(animate && Window.IsVisible && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
                transform.BeginAnimation(TranslateTransform.XProperty,new DoubleAnimation(from,to,TimeSpan.FromMilliseconds(175)){
                    EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop});
        }
        internal void SetTun(bool on,bool changing,bool available,bool locked=false,ConnectionMode mode=ConnectionMode.Tun,ConnectionMode activeMode=ConnectionMode.Tun)
        {
            reflectingMode=true;
            try {Get<RadioButton>(modeControls[(int)(on ? activeMode : mode)]).IsChecked=true;}
            finally{reflectingMode=false;}
            SetServiceIndicator(on,changing,locked);
            var track=Get<Grid>("ModeTrack");
            track.IsEnabled=available && !on && !changing && !locked;
            track.ToolTip=on ? "关闭服务后可更换模式" : "选择要开启的服务模式";
            ToolTipService.SetShowOnDisabled(track,true);
            string target=ModeName(mode),active=ModeName(activeMode);
            var button=Get<Button>("Tun");
            button.Background=button.BorderBrush=BrushOf(locked?"#AA431F":on?"#143559":"#2159D6");
            button.Content=changing ? "处理中…" : on ? "关闭服务" : locked ? "离线修复" : "开启服务";
            button.IsEnabled=available && !changing;
            button.ToolTip=on ? "关闭"+active+"模式服务，并结束托管应用" : locked ? "检查并清理旧版专线规则，恢复本机代理" : "按所选的"+target+"模式开启服务";
            Get<TextBlock>("TunCaption").Text=changing ? "正在处理" : on ? (activeMode==ConnectionMode.Tun?"全局 TUN":active)+" 已开启" : locked ? "需要修复" : "尚未连接";
            Get<Grid>("StatusDot").ToolTip=Get<TextBlock>("TunCaption").Text;
            Get<Button>("DirectDownload").IsEnabled=on && available && !changing;
        }

        internal void SetEdge(bool enabled,bool running,bool starting=false)
        {
            var button=Get<Button>("DirectEdge");
            button.IsEnabled=enabled;
            button.Content=starting ? "正在打开 Edge…" : running ? "新建 Edge 标签页" : "打开直连 Edge";
        }

        internal void SetTestAvailability(bool available,bool queued)
        {
            var button=Get<Button>("Test");
            button.IsEnabled=available;
            Get<TextBlock>("TestCaption").Text=queued ? "等待测试" : testing ? "测试中…" : "测试连接";
            button.ToolTip=queued ? "当前操作结束后将自动检测" : "通过选定线路检查 Codex 服务连接";
        }

        public void SetTestInProgress(bool active)
        {
            testing = active;
            var button = Get<Button>("Test");
            if (active) button.Opacity = .86;
            else button.ClearValue(UIElement.OpacityProperty);
            Get<TextBlock>("TestCaption").Text = active ? "测试中…" : "测试连接";
            Get<Ellipse>("ProbeRing").Opacity = active ? .48 : 0;
            UpdateProbeMotion();
        }

        public void SetRouteConnected(bool connected)
        {
            if (routeConnected == connected) return;
            routeConnected = connected;
            UpdateProbeMotion();
        }

        private void UpdateProbeMotion()
        {
            var wires = Get<Grid>("ProbeWires");
            bool visible = wires.IsEnabled && wires.IsVisible && Window.WindowState != WindowState.Minimized;
            var scroller = Get<ScrollViewer>("Scroller");
            if (visible && scroller.VerticalOffset > 0)
            {
                double top = wires.TranslatePoint(new Point(),scroller).Y;
                double bottom = wires.TranslatePoint(new Point(0,wires.ActualHeight),scroller).Y;
                visible = bottom > 0 && top < scroller.ActualHeight;
            }
            ribbon.SetMotion(routeConnected,testing,visible);
            bool move = visible && ribbon.IsMoving;
            if (move == probeMoving) return;
            probeMoving = move;
            if (move) probeMotion.Begin(Window,HandoffBehavior.SnapshotAndReplace,true);
            else
            {
                double held = ribbon.Seconds;
                probeMotion.Remove(Window);
                ribbon.Seconds = held;
            }
        }

        public void SetRuntime(string forwarding, string processes, string latestFailure)
        {
            SetValue(1, forwarding);
            if (displayedProcesses != processes)
            {
                displayedProcesses = processes;
                var summary = processes ?? "";
                int split = summary.IndexOf(" 个 · ",StringComparison.Ordinal);
                int count;
                bool counted = split > 0 && Int32.TryParse(summary.Substring(0,split),out count);
                processCount.Text = counted ? summary.Substring(0,split) + " 个" : "";
                processCount.Visibility = counted ? Visibility.Visible : Visibility.Collapsed;
                SetValue(2,counted ? summary.Substring(split + " 个 · ".Length).Replace("、",Environment.NewLine) : processes);
            }
            SetValue(3, latestFailure);
        }

        public void ShowSettings()
        {
            if (canOpenSettings && !InSettings) Navigate(true);
        }

        internal bool InSettings { get { return Get<StackPanel>("Preferences").Visibility == Visibility.Visible; } }
        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private void Wire(string name, Action action) { Get<Button>(name).Click += delegate { action(); }; }
        private static void Raise(Action action) { if (action != null) action(); }
        private static SolidColorBrush BrushOf(string hex)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            brush.Freeze();
            return brush;
        }
        private void SetValue(int i, string text)
        {
            string value = String.IsNullOrWhiteSpace(text) ? "暂无记录" : text;
            if(i==3 && values[i].Text!=value)
                values[i].Foreground=value.StartsWith("暂无",StringComparison.Ordinal) ?
                    (Brush)Window.FindResource("Muted") : BrushOf("#A33A29");
            if (values[i].Text != value) values[i].Text = value;
        }
        private void ConfigureRecords()
        {
            var grid = Get<Grid>("Records");
            string[] labels = { "当前线路", "转发记录", "托管进程", "最近失败" };
            for (int row = 0; row < labels.Length; row++)
            {
                var divider = new Border
                {
                    BorderThickness = new Thickness(0, row == 0 ? 0 : 1, 0, 0),
                    BorderBrush = (Brush)Window.FindResource("Line"),
                    IsHitTestVisible = false
                };
                Grid.SetRow(divider, row);
                Grid.SetColumnSpan(divider, 2);
                grid.Children.Add(divider);
                var label = new TextBlock { Text = labels[row], Style = (Style)Window.FindResource("Small"), LineHeight = 22 };
                var captions = new StackPanel { Margin = new Thickness(0,6,8,6) };
                captions.Children.Add(label);
                if (row == 2)
                {
                    processCount.Style = (Style)Window.FindResource("Small");
                    processCount.Margin = new Thickness(0,2,0,0);
                    processCount.Visibility = Visibility.Collapsed;
                    captions.Children.Add(processCount);
                }
                Grid.SetRow(captions,row);
                grid.Children.Add(captions);
                var value = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,6,0,6), LineHeight = 22, FontSize = 14 };
                System.Windows.Automation.AutomationProperties.SetLabeledBy(value, label);
                FrameworkElement cell = row == 2 ? AddProcessScroller(value, label) : (FrameworkElement)value;
                Grid.SetColumn(cell, 1);
                Grid.SetRow(cell, row);
                grid.Children.Add(cell);
                values[row] = value;
            }
        }
        private ScrollViewer AddProcessScroller(TextBlock value, TextBlock label)
        {
            value.Margin = new Thickness(0,0,6,0);
            var scroller = new ScrollViewer
            {
                Content = value, Margin = new Thickness(0,6,0,6), MaxHeight = 66,
                Style = (Style)Get<ScrollViewer>("Scroller").FindResource("ProcessViewer"),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                PanningMode = PanningMode.VerticalOnly, Focusable = false
            };
            Window.RegisterName("ManagedProcessScroll", scroller);
            System.Windows.Automation.AutomationProperties.SetAutomationId(scroller, "ManagedProcessScroll");
            System.Windows.Automation.AutomationProperties.SetLabeledBy(scroller, label);
            KeyboardNavigation.SetTabIndex(scroller, 85);
            scroller.ScrollChanged += delegate { scroller.Focusable = scroller.ScrollableHeight > 0; };

            // Let the overview continue scrolling when this list reaches either edge.
            var overview = Get<ScrollViewer>("Scroller");
            scroller.PreviewMouseWheel += delegate(object sender, MouseWheelEventArgs e)
            {
                bool atEdge = e.Delta > 0 ? scroller.VerticalOffset <= 0 :
                    scroller.VerticalOffset >= scroller.ScrollableHeight;
                if (!atEdge) return;
                e.Handled = true;
                var outerWheel = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) {
                    RoutedEvent = UIElement.MouseWheelEvent
                };
                overview.RaiseEvent(outerWheel);
            };
            return scroller;
        }

        private void Discard()
        {
            AppPath = savedPath;
            Get<CheckBox>("AllowUnproxied").IsChecked=savedUnproxied;
            Get<CheckBox>("UseRegularData").IsChecked = savedRegular;
            Get<PasswordBox>("ProxyInput").Clear();
            ClearImportedDraft();
            Navigate(false);
        }
        private void Navigate(bool settings)
        {
            var overview = Get<StackPanel>("Overview");
            var preferences = Get<StackPanel>("Preferences");
            overview.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
            preferences.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("SettingsLabel").Text = settings ? "返回" : "设置";
            var button = Get<Button>("Settings");
            button.ToolTip = settings ? "返回概览并放弃未保存的更改" : "连接设置  (Ctrl+,)";
            System.Windows.Automation.AutomationProperties.SetName(button, settings ? "返回概览" : "连接设置");
            button.IsEnabled = settings || canOpenSettings;
            Get<TextBlock>("SettingsFeedback").Visibility = Visibility.Collapsed;
            var scroll=Get<ScrollViewer>("Scroller");
            scroll.VerticalScrollBarVisibility=settings?ScrollBarVisibility.Auto:ScrollBarVisibility.Hidden;
            scroll.ScrollToTop();
            if (settings) Get<CheckBox>("HideAfterLaunch").Focus();
            else button.Focus();
            if (UseMotion)
            {
                var page=settings?preferences:overview;
                var offset=new TranslateTransform();
                page.RenderTransform=offset;
                var move=new DoubleAnimation(settings?12:-12,0,TimeSpan.FromMilliseconds(230)){
                    EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop};
                offset.BeginAnimation(TranslateTransform.XProperty,move);
                var fade = new DoubleAnimation(.68, 1, new Duration(TimeSpan.FromMilliseconds(165)));
                fade.FillBehavior = FillBehavior.Stop;
                (settings ? preferences : overview).BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }
        private void Adapt()
        {
            double width = Window.ActualWidth;
            bool narrow = width < 430;
            bool compact = width < 630;
            bool stacked = width < 661;
            double inset = compact ? 12 : 24;
            var headerPadding = new Thickness(narrow ? 4 : 8, 0, narrow ? 4 : 8, 0);
            foreach (string name in new[] {"Traffic", "Repair", "Settings"})
                Get<Button>(name).Padding = headerPadding;
            foreach (string name in new[] {"SyncNode", "Model", "Exit"})
                Get<Button>(name).Padding = new Thickness(6,0,6,0);

            Get<FrameworkElement>("TestIcon").Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Test").Width = narrow ? 78 : 106;
            Get<Grid>("TitleRow").MinHeight = width < 510 ? 66 : 44;
            Get<TextBlock>("StateTitle").FontSize = width < 390 ? 20 : width < 510 ? 22 : 28;
            Get<Button>("Test").VerticalAlignment = width < 510 ? VerticalAlignment.Center : VerticalAlignment.Top;
            Get<Grid>("StatusDot").ToolTip=Get<TextBlock>("TunCaption").Text;
            Get<StackPanel>("Headline").Margin=compact ? new Thickness(16,11,16,0) : new Thickness(24,16,24,0);
            bool split=width>=746;
            var prefGrid=Get<Grid>("SettingsColumns");
            prefGrid.ColumnDefinitions[0].Width=split?new GridLength(280):new GridLength(1,GridUnitType.Star);
            prefGrid.ColumnDefinitions[1].Width=split?new GridLength(1,GridUnitType.Star):new GridLength(0);
            var editor=Get<Border>("SettingsGlass");
            Grid.SetColumn(editor,split?1:0);
            Grid.SetRow(editor,split?0:1);
            Get<StackPanel>("QuickPreferences").Margin=new Thickness(0,0,split?16:0,0);
            editor.Padding=new Thickness(compact?14:22);
            Get<TextBlock>("ProductName").FontSize=narrow?17:20;
            Get<StackPanel>("StatusBody").Margin = compact ? new Thickness(13,12,13,12) : new Thickness(23,16,23,16);
            Get<Grid>("Diagram").Height = width < 510 ? 125 : 138;

            var tun = Get<Button>("Tun");
            bool hasPorts=Get<WrapPanel>("PortActions").Visibility==Visibility.Visible;
            Get<TextBlock>("TunCaption").Visibility=width<(hasPorts?795:635) ? Visibility.Collapsed : Visibility.Visible;
            Get<Grid>("ModeTrack").Width=narrow ? 153 : width<710 ? 186 : 216;
            var ports = Get<WrapPanel>("PortActions");
            Grid.SetRow(tun, compact ? 1 : 0);
            Grid.SetRow(Get<StackPanel>("TunState"), compact ? 1 : 0);
            Grid.SetColumn(ports, compact ? 0 : 1);
            Grid.SetColumnSpan(ports, compact ? 3 : 1);
            ports.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            ports.Margin = compact ? new Thickness(-6,0,0,1) : new Thickness(4,0,4,0);
            tun.Margin = new Thickness(compact ? 3 : 10,0,0,0);
            tun.MinWidth = compact ? 90 : width<730 ? 108 : 126;
            tun.Padding = new Thickness(compact ? 8 : 14,0,compact ? 8 : 14,0);

            Get<Grid>("Header").Margin = new Thickness(inset, compact ? 4 : 9, compact ? 6 : 15,compact?4:8);
            Get<Grid>("ContentArea").Margin = new Thickness(inset, compact ? 4 : 5, inset,16);

            var columns = Get<Grid>("OverviewColumns").ColumnDefinitions;
            columns[0].Width = new GridLength(stacked ? 1 : 1.08,GridUnitType.Star);
            columns[1].Width = stacked ? new GridLength(0) : new GridLength(1,GridUnitType.Star);
            var runtime = Get<Border>("RuntimePane");
            Grid.SetColumn(runtime, stacked ? 0 : 1);
            Grid.SetRow(runtime, stacked ? 1 : 0);
            runtime.BorderThickness = stacked ? new Thickness(0,1,0,0) : new Thickness(1,0,0,0);
            Get<StackPanel>("AppsPane").Margin = compact ? new Thickness(12,13,12,12) : new Thickness(19,17,18,15);
            Get<StackPanel>("RuntimeBody").Margin = compact ? new Thickness(13,13,13,8) : new Thickness(20,17,20,9);
            foreach (string name in new[] {"Launch", "Antigravity", "DirectEdge", "DirectDownload"})
                Get<Button>(name).Padding = new Thickness(width<760 ? 3 : 6, 3, width<760 ? 3 : 6, 3);
        }
    }
}
