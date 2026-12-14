using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace CodexLink
{
    public sealed class RepairView
    {
        public Window Window { get; private set; }
        public event Action DetectRequested, OfflineRepairRequested, AskRequested, FixRequested, ApplyRequested, SaveApiRequested, HistoryRequested, GuideRequested;
        private string savedBase = "", savedProxyLabel = "";
        private bool savedKey, clearProxy, loadingApi, applyPermitted, applyAvailable, hasSuggestion;

        public RepairView(Window owner)
        {
            if (owner == null) throw new ArgumentNullException("owner");
            using (Stream stream = typeof(RepairView).Assembly.GetManifestResourceStream("Repair.xaml"))
            {
                if (stream == null) throw new FileNotFoundException("缺少内置维修界面 Repair.xaml。");
                Window = (Window)XamlReader.Load(stream);
            }
            Window.Resources.MergedDictionaries.Add(owner.Resources);
            Window.Owner = owner;
            Window.FontFamily = owner.FontFamily;
            Window.Width = Math.Min(Window.Width, SystemParameters.WorkArea.Width);
            Window.Height = Math.Min(Window.Height, SystemParameters.WorkArea.Height);
            Window.SizeChanged += delegate { LayoutPanel(); };
            Window.Loaded += delegate { LayoutPanel(); PositionTab(false); };
            Find<TabControl>("Tabs").SizeChanged += delegate { PositionTab(false); };
            Find<CheckBox>("AutoAskInput").Checked += delegate { UpdateAutomation(); };
            Find<CheckBox>("AutoAskInput").Unchecked += delegate { UpdateAutomation(); };
            Find<TextBox>("GuideSearch").TextChanged += delegate
            {
                var text=Find<TextBox>("GuideSearch").Text;
                Find<TextBlock>("SearchHint").Visibility=text.Length==0?Visibility.Visible:Visibility.Collapsed;
                Find<TextBlock>("FindMessage").Visibility=Visibility.Collapsed;
                Find<Button>("FindNext").IsEnabled=!String.IsNullOrWhiteSpace(text);
                Find<TextBox>("GuideText").Select(0,0);
            };
            Find<TextBox>("GuideSearch").KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if(e.Key==Key.Return){SearchGuide((Keyboard.Modifiers & ModifierKeys.Shift)!=0); e.Handled=true;}
            };
            Find<Button>("FindNext").Click += delegate { SearchGuide(false); };
            Window.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if(e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control && Find<TabItem>("GuideTab").IsSelected)
                {
                    var input=Find<TextBox>("GuideSearch");
                    input.Focus(); input.SelectAll(); e.Handled=true;
                }
            };
            Find<TabControl>("Tabs").SelectionChanged += delegate(object sender, SelectionChangedEventArgs e)
            {
                if (!Object.ReferenceEquals(sender, e.OriginalSource)) return;
                PositionTab(true);
                if (Find<TabItem>("HistoryTab").IsSelected) Raise(HistoryRequested);
                if (Find<TabItem>("GuideTab").IsSelected) Raise(GuideRequested);
            };
            Find<Button>("ShowDetails").Click += delegate
            {
                var scroll=Find<ScrollViewer>("CheckScroll");
                var panel=Find<StackPanel>("DiagnosticSection");
                var target=panel.IsVisible ? Find<TextBox>("DiagnosticText") : Find<TextBox>("AdviceText");
                if(target.IsVisible) target.Focus();
                else Find<Button>("Apply").Focus();
                scroll.ScrollToVerticalOffset(Find<Border>("CheckSheet").ActualHeight);
            };
            Find<Button>("Detect").Click += delegate { Raise(DetectRequested); };
            Find<Button>("OfflineRepair").Click += delegate { Raise(OfflineRepairRequested); };
            Find<Button>("Ask").Click += delegate { Raise(AskRequested); };
            Find<Button>("Fix").Click += delegate { Raise(FixRequested); };
            Find<Button>("Apply").Click += delegate { Raise(ApplyRequested); };
            Find<Button>("SaveApi").Click += delegate { Raise(SaveApiRequested); };
            Find<CheckBox>("UseVaultInput").Checked += delegate { ShowProvider(); };
            Find<CheckBox>("UseVaultInput").Unchecked += delegate { ShowProvider(); };
            Find<Button>("RefreshHistory").Click += delegate { Raise(HistoryRequested); };
            Find<TextBox>("BaseInput").TextChanged += delegate
            {
                if (loadingApi) return;
                // Never carry a newly entered key across an endpoint edit.
                Find<PasswordBox>("KeyInput").Clear();
                UpdateKeyHint();
            };
            Find<PasswordBox>("ProxyInput").PasswordChanged += delegate
            {
                if (loadingApi) return;
                clearProxy = false;
                UpdateProxyHint();
            };
            Find<Button>("ClearProxy").Click += delegate
            {
                Find<PasswordBox>("ProxyInput").Clear();
                clearProxy = true;
                UpdateProxyHint();
            };
            Window.Closed += delegate
            {
                loadingApi = true;
                Find<PasswordBox>("KeyInput").Clear();
                Find<PasswordBox>("ProxyInput").Clear();
            };
            SetApi("", "", false, "", false);
            SetActions(true, false, false, true);
            SetOfflineRepair(false, false);
        }

        void LayoutPanel()
        {
            double width = Find<Grid>("RepairRoot").ActualWidth;
            bool narrow = width < 500;
            double inset = narrow ? 12 : 24;
            double gap = Window.ActualHeight < 470 ? 8 : 20;
            Find<Grid>("StatusRow").Margin = Window.ActualHeight < 470 ? new Thickness(0,12,0,12) : new Thickness(0,22,0,22);
            Find<Grid>("RepairBody").Margin = new Thickness(inset, gap, inset, gap);
            Find<StackPanel>("Heading").Visibility = Window.ActualHeight < 470 ? Visibility.Collapsed : Visibility.Visible;
            foreach(string name in new[]{"CheckSheet","ApiSheet","HistorySheet","GuideSheet"})
                Find<Border>(name).Padding = new Thickness(narrow ? 16 : 24,0,narrow ? 16 : 24,0);
            foreach(string name in new[]{"OfflineRepair","Detect"})
            {
                var action=Find<Button>(name);
                Grid.SetRowSpan(action, narrow ? 1 : 2);
                action.MinWidth = narrow ? 100 : 112;
            }
            foreach(string name in new[]{"OfflineHint","DetectHint"})
                Grid.SetColumnSpan(Find<TextBlock>(name), narrow ? 2 : 1);
            var results=Find<Button>("ShowDetails");
            Grid.SetColumnSpan(Find<StackPanel>("StatusContent"),narrow?2:1);
            Grid.SetRow(results,narrow?1:0);
            Grid.SetColumn(results,narrow?1:2);
            results.Margin=narrow?new Thickness(-8,2,0,-10):new Thickness(8,0,0,0);
            var ai=Find<WrapPanel>("AiActions");
            bool stackAi=width<585;
            Grid.SetColumnSpan(Find<StackPanel>("AiInfo"),stackAi?2:1);
            Grid.SetRow(ai,stackAi?1:0);
            Grid.SetColumn(ai,stackAi?0:1);
            Grid.SetColumnSpan(ai,stackAi?2:1);
            ai.Margin=stackAi?new Thickness(0,10,0,0):new Thickness(12,0,0,0);
        }
        void PositionTab(bool animate)
        {
            var tabs=Find<TabControl>("Tabs");
            if(tabs.SelectedIndex<0 || tabs.Items.Count==0 || tabs.ActualWidth<=0) return;
            var marker=tabs.Template.FindName("TabIndicator",tabs) as Border;
            if(marker==null) return;
            var motion=(TranslateTransform)marker.RenderTransform;
            if(motion.IsFrozen){motion=motion.Clone();marker.RenderTransform=motion;}
            double x=(tabs.SelectedIndex+.5)*tabs.ActualWidth/tabs.Items.Count-marker.Width*.5;
            double from=motion.X;
            motion.BeginAnimation(TranslateTransform.XProperty,null);
            motion.X=x;
            if(animate && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && Math.Abs(from-x)>1)
                motion.BeginAnimation(TranslateTransform.XProperty,new DoubleAnimation(from,x,TimeSpan.FromMilliseconds(180)) {
                    EasingFunction=new ExponentialEase{Exponent=5, EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop});
        }
        void UpdateAutomation()
        {
            Find<CheckBox>("AutoRepairInput").IsEnabled = AutoAsk && Find<CheckBox>("AutoAskInput").IsEnabled;
        }
        void SearchGuide(bool previous)
        {
            var source=Find<TextBox>("GuideText");
            string query=Find<TextBox>("GuideSearch").Text.Trim();
            if(query.Length==0) return;
            string body=source.Text;
            int offset=source.SelectionStart;
            int index;
            if(previous)
            {
                index=offset>0 ? body.LastIndexOf(query,offset-1,StringComparison.OrdinalIgnoreCase) : -1;
                if(index<0) index=body.LastIndexOf(query,StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                index=body.IndexOf(query,offset+source.SelectionLength,StringComparison.OrdinalIgnoreCase);
                if(index<0) index=body.IndexOf(query,StringComparison.OrdinalIgnoreCase);
            }
            var message=Find<TextBlock>("FindMessage");
            message.Visibility=Visibility.Visible;
            message.Text="指南中没有匹配内容。";
            if(index<0) {source.Select(0,0);return;}
            int total=0,position=0;
            for(int hit=0;(hit=body.IndexOf(query,hit,StringComparison.OrdinalIgnoreCase))>=0;hit+=query.Length)
            {
                total++;
                if(hit==index) position=total;
            }
            message.Text=position==0 ? "共找到 "+total+" 处" : "第 "+position+" 处，共 "+total+" 处";
            source.Select(index,query.Length);
            int line=source.GetLineIndexFromCharacterIndex(index);
            if(line>=0) source.ScrollToLine(line);
        }

        public string ApiBase { get { return Find<TextBox>("BaseInput").Text.Trim(); } }
        public string ApiModel { get { return Find<TextBox>("ModelInput").Text.Trim(); } }
        public string ApiKeyDraft { get { return Find<PasswordBox>("KeyInput").Password.Trim(); } }
        public string BackupProxyDraft
        {
            get
            {
                if (clearProxy) return "";
                string entry = Find<PasswordBox>("ProxyInput").Password.Trim();
                return entry.Length == 0 ? null : entry;
            }
        }
        public bool AutoAsk { get { return Find<CheckBox>("AutoAskInput").IsChecked == true; } }
        public bool AutoRepair { get { return AutoAsk && Find<CheckBox>("AutoRepairInput").IsChecked == true; } }
        public bool UseVault { get { return Find<CheckBox>("UseVaultInput").IsChecked == true; } }
        void ShowProvider()
        {
            Find<StackPanel>("ManualApiFields").Visibility = UseVault ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("VaultHint").Visibility = UseVault ? Visibility.Visible : Visibility.Collapsed;
        }
        public void SetApi(string apiBase, string model, bool hasKey, string backupLabel, bool autoAsk,bool useVault=false,bool autoRepair=false)
        {
            loadingApi = true;
            try
            {
                savedBase = (apiBase ?? "").Trim();
                savedKey = hasKey;
                savedProxyLabel = backupLabel ?? "";
                clearProxy = false;
                Find<TextBox>("BaseInput").Text = savedBase;
                Find<TextBox>("ModelInput").Text = model ?? "";
                Find<PasswordBox>("KeyInput").Clear();
                Find<PasswordBox>("ProxyInput").Clear();
                Find<CheckBox>("AutoAskInput").IsChecked = autoAsk;
                Find<CheckBox>("AutoRepairInput").IsChecked = autoRepair;
                Find<CheckBox>("UseVaultInput").IsChecked = useVault;
                ShowProvider();
                UpdateKeyHint();
                UpdateProxyHint();
                SetApiFeedback("");
            }
            finally { loadingApi = false; }
        }
        public void SetApiFeedback(string text)
        {
            var label = Find<TextBlock>("ApiFeedback");
            label.Text = text ?? "";
            label.Visibility = Visible(text);
            if (label.IsVisible) label.BringIntoView();
        }
        public void ShowApiSettings() { Find<TabItem>("ApiTab").IsSelected = true; }
        public void SetStatus(string title, string detail, string tone)
        {
            bool changed=Find<TextBlock>("StatusTitle").Text!=(title??"") || Find<TextBlock>("StatusDetail").Text!=(detail??"");
            Find<TextBlock>("StatusTitle").Text=title??"";
            Find<TextBlock>("StatusDetail").Text=detail??"";
            string color=tone=="error"?"#B93729":tone=="ok"?"#00796C":"#2159D6";
            string tint=tone=="error"?"#FFF0ED":tone=="ok"?"#E0F6F1":"#ECF2FF";
            string shape=tone=="error"?"M 12,4 L12,13 M12,18 L12,19":
                tone=="ok"?"M4,12 L10,18 20,6":tone=="busy"?"M2,12 L7,12 10,5 14,19 17,10 19,12 22,12":
                "M 10.5,3.5 A7,7 0 1 1 10.49,3.5 M15.6,15.6 L21,21";
            Find<Border>("StatusTint").Background=(SolidColorBrush)new BrushConverter().ConvertFromString(tint);
            var mark=Find<System.Windows.Shapes.Path>("StatusMark");
            mark.Stroke=(SolidColorBrush)new BrushConverter().ConvertFromString(color);
            mark.Data=Geometry.Parse(shape);
            if(changed && Find<TabItem>("CheckTab").IsSelected) Find<ScrollViewer>("CheckScroll").ScrollToTop();
        }
        void UpdateDetails()
        {
            bool details=hasSuggestion || Find<StackPanel>("DiagnosticSection").Visibility==Visibility.Visible ||
                Find<StackPanel>("AdviceSection").Visibility==Visibility.Visible;
            Find<Button>("ShowDetails").Visibility=details?Visibility.Visible:Visibility.Collapsed;
        }
        public void SetDiagnostic(string report)
        {
            Find<TextBox>("DiagnosticText").Text = report ?? "";
            Find<StackPanel>("DiagnosticSection").Visibility = Visible(report);
            UpdateDetails();
        }
        public void SetAdvice(string text)
        {
            Find<TextBox>("AdviceText").Text = text ?? "";
            Find<StackPanel>("AdviceSection").Visibility = Visible(text);
            UpdateDetails();
        }
        public void SetAction(string name, string impact, bool enabled, string reason)
        {
            hasSuggestion = !String.IsNullOrWhiteSpace(name);
            Find<Border>("ActionSection").Visibility = Visible(name);
            Find<TextBlock>("ActionName").Text = name ?? "";
            Find<TextBlock>("Impact").Text = impact ?? "";
            Find<TextBlock>("Reason").Text = reason ?? "";
            Find<TextBlock>("Reason").Visibility = Visible(reason);
            applyPermitted = enabled;
            UpdateDetails();
            UpdateApply();
        }
        public void SetOfflineRepair(bool available, bool active)
        {
            var button = Find<Button>("OfflineRepair");
            button.IsEnabled = available && !active;
            Find<TextBlock>("OfflineHint").Text=active ? "请先关闭专线服务，再修复本机网络。" :
                "无需联网。清理残留，按需还原代理。";
            button.ToolTip = active ? "请先关闭专线服务，再修复本机网络。" :
                "无需联网或 AI。清理旧版专线规则，按需还原 Windows 代理。";
        }
        public void SetActions(bool detect, bool ask, bool apply, bool editApi)
        {
            Find<Button>("Detect").IsEnabled = detect;
            Find<Button>("Ask").IsEnabled = ask;
            Find<Button>("Fix").IsEnabled = ask;
            applyAvailable = apply;
            UpdateApply();
            foreach (string name in new[]{"UseVaultInput","BaseInput","ModelInput","KeyInput","ProxyInput","ClearProxy","AutoAskInput","SaveApi"})
                Find<Control>(name).IsEnabled = editApi;
            UpdateAutomation();
        }
        public void SetHistory(string text) { Find<TextBox>("HistoryText").Text = Empty(text, "尚无维修记录。"); }
        public void SetGuide(string text) { Find<TextBox>("GuideText").Text = Empty(text, "内置指南暂时不可用。"); }
        private void UpdateApply() { Find<Button>("Apply").IsEnabled = hasSuggestion && applyPermitted && applyAvailable; }
        private void UpdateKeyHint()
        {
            string hint;
            if (savedKey && !String.Equals(ApiBase,savedBase,StringComparison.Ordinal)) hint = "地址已更换。请为新地址填写 API Key，原 Key 仅用于已保存的地址。";
            else if (savedKey) hint = "已保存此地址的 API Key。留空保留，输入新 Key 可替换。";
            else hint = "填写该服务的 API Key。保存后将隐藏显示。";
            Find<TextBlock>("KeyHint").Text = hint;
        }
        private void UpdateProxyHint()
        {
            using (var draft = Find<PasswordBox>("ProxyInput").SecurePassword)
                Find<TextBlock>("ProxyHint").Text = clearProxy ? "保存后将改为直连。" :
                    draft.Length > 0 ? "已填写新的维修代理，保存后生效。" :
                    String.IsNullOrWhiteSpace(savedProxyLabel) ? "当前通过本机直连。" : "当前连接方式　" + savedProxyLabel;
        }
        private T Find<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private static string Empty(string value,string fallback) { return String.IsNullOrWhiteSpace(value) ? fallback : value; }
        private static Visibility Visible(string text) { return String.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible; }
        private static void Raise(Action action) { if (action != null) action(); }
    }
}
