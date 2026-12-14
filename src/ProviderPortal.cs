using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CodexLink
{
    internal sealed class PortalReply
    {
        internal readonly string State;
        internal readonly int Port, Minutes;
        internal readonly bool Reauthenticated;
        internal PortalReply(string state,int port=0,int minutes=0,bool reauthenticated=false)
        { State=state; Port=port; Minutes=minutes; Reauthenticated=reauthenticated; }
    }

    // Reuse normal site navigation and controls in a dedicated browser profile.
    // Password fields, cookies, requests and responses stay inside WebView2.
    internal sealed class ProviderPortal : IDisposable
    {
        const string Host="my.vip16888.com";
        const string Panel="https://my.vip16888.com/usercenter/user/mysinglenode.html";
        readonly string root;
        readonly WebView2 browser;
        readonly Window window;
        readonly string script;
        readonly JavaScriptSerializer json=new JavaScriptSerializer {MaxJsonLength=2048,RecursionLimit=8};
        bool closed, navigating;

        internal ProviderPortal(string root,bool visible,Window owner=null)
        {
            this.root=root;
            using(var input=typeof(ProviderPortal).Assembly.GetManifestResourceStream("ProviderPortal.js"))
            using(var reader=new StreamReader(input)) script=reader.ReadToEnd().Trim();
            browser=new WebView2();
            window=new Window {
                Title="专线官网登录 · "+Host, Width=940, Height=716, MinWidth=440, MinHeight=430,
                ShowInTaskbar=false, ShowActivated=visible, FontFamily=new FontFamily("Segoe UI, Microsoft YaHei UI"),
                Background=new SolidColorBrush(Color.FromRgb(239,244,249))
            };
            if(visible)
            {
                if(owner!=null && owner.IsVisible) window.Owner=owner;
                window.WindowStartupLocation=window.Owner!=null?WindowStartupLocation.CenterOwner:WindowStartupLocation.CenterScreen;
            }
            else
            {
                window.WindowStartupLocation=WindowStartupLocation.Manual;
                window.Left=-24000; window.Top=-24000;
            }
            var layout=new DockPanel();
            if(visible)
            {
                var hint=new TextBlock { Padding=new Thickness(16,13,16,13), TextWrapping=TextWrapping.Wrap,
                    Foreground=new SolidColorBrush(Color.FromRgb(24,40,61)),
                    Text=Host+"　请在官网完成登录。可以用 Luma Vault 填写账号，助手会保存这个独立登录会话。" };
                DockPanel.SetDock(hint,Dock.Top);
                layout.Children.Add(hint);
            }
            layout.Children.Add(browser);
            window.Content=layout;
            window.Closed+=delegate {closed=true; browser.Dispose();};
        }

        static bool Allowed(string url)
        {
            Uri uri;
            return Uri.TryCreate(url,UriKind.Absolute,out uri) && uri.Scheme=="https" && uri.IdnHost==Host &&
                uri.IsDefaultPort && uri.UserInfo.Length==0;
        }

        internal async Task Start(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            BundledLibraries.PrepareWebView(root);
            window.Show();
            var options=new CoreWebView2EnvironmentOptions(
                "--no-proxy-server --disable-background-networking --disable-background-timer-throttling");
            var environment=await Before(CoreWebView2Environment.CreateAsync(null,Path.Combine(root,"provider-browser"),options),15000,token);
            if(closed) throw new OperationCanceledException();
            await Before(browser.EnsureCoreWebView2Async(environment),15000,token);
            if(closed) throw new OperationCanceledException();
            var core=browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled=false;
            core.Settings.AreHostObjectsAllowed=false;
            core.Settings.IsWebMessageEnabled=false;
            core.Settings.IsPasswordAutosaveEnabled=false;
            core.Settings.IsGeneralAutofillEnabled=false;
            core.NavigationStarting+=(sender,args)=>
            {
                args.Cancel=!Allowed(args.Uri);
                if(!args.Cancel) navigating=true;
            };
            core.ContentLoading+=(sender,args)=>{if(!args.IsErrorPage) navigating=false;};
            core.DOMContentLoaded+=(sender,args)=>navigating=false;
            core.NavigationCompleted+=(sender,args)=>
            {
                navigating=false;
#if PORT_RECOVERY_TESTS
                var uri=browser.Source;
                NavigationResult=(uri==null?"":uri.GetLeftPart(UriPartial.Path))+
                    " "+args.HttpStatusCode+" "+args.WebErrorStatus;
#endif
            };
            core.NewWindowRequested+=(sender,args)=>args.Handled=true;
            core.DownloadStarting+=(sender,args)=>args.Cancel=true;
            core.PermissionRequested+=(sender,args)=>args.State=CoreWebView2PermissionState.Deny;
#if PORT_RECOVERY_TESTS
            if(FixtureDirectory!=null)
                core.SetVirtualHostNameToFolderMapping(Host,FixtureDirectory,CoreWebView2HostResourceAccessKind.DenyCors);
#endif
            GoToPanel();
        }

        void GoToPanel()
        {
            navigating=true;
            browser.CoreWebView2.Navigate(Panel);
        }

        async Task<PortalReply> Invoke(string command,RecoveryTarget target,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(closed) throw new OperationCanceledException();
            var core=browser.CoreWebView2;
            if(core==null || !Allowed(core.Source)) return new PortalReply("loading");
            string code=script+"("+json.Serialize(command)+","+json.Serialize(target.Exit.ToString())+","+
                target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)+")";
            string response=await Before(core.ExecuteScriptAsync(code),6000,token);
            var data=json.Deserialize<Dictionary<string,object>>(response);
            if(data==null) return new PortalReply("loading");
            object state,port,minutes;
            if(!data.TryGetValue("state",out state) || !data.TryGetValue("port",out port) ||
               !data.TryGetValue("minutes",out minutes) || !(state is string) || !(port is int) || !(minutes is int))
                return new PortalReply("unavailable");
            return new PortalReply((string)state,(int)port,(int)minutes);
        }

        internal async Task<PortalReply> Inspect(RecoveryTarget target,CancellationToken token)
        {
            var limit=Stopwatch.StartNew();
            while(limit.Elapsed<TimeSpan.FromSeconds(24))
            {
                var reply=await Invoke("inspect",target,token);
                if(reply.State!="loading") return reply;
                await Task.Delay(350,token);
            }
            return new PortalReply("unavailable");
        }

        internal async Task<PortalReply> WaitForLogin(RecoveryTarget target,CancellationToken token)
        {
            var limit=Stopwatch.StartNew();
            while(limit.Elapsed<TimeSpan.FromMinutes(6))
            {
                var reply=await Invoke("inspect",target,token);
                if(reply.State=="ready" || reply.State=="ambiguous") return reply;
                var uri=browser.Source;
                if(!navigating && uri!=null && Allowed(uri.AbsoluteUri) &&
                    uri.AbsolutePath!="/signin.html" && uri.AbsolutePath!="/usercenter/user/mysinglenode.html") GoToPanel();
                await Task.Delay(450,token);
            }
            return new PortalReply("login");
        }

        internal async Task<PortalReply> Rotate(RecoveryTarget target,Action beforeSubmit,CancellationToken token)
        {
            if((await Invoke("open",target,token)).State!="opened") return new PortalReply("unavailable");
            if((await Invoke("confirm",target,token)).State!="confirmed") return new PortalReply("unavailable");
            token.ThrowIfCancellationRequested();
            beforeSubmit();
            if((await Invoke("send",target,token)).State!="sent") return new PortalReply("unconfirmed");
            var limit=Stopwatch.StartNew();
            while(limit.Elapsed<TimeSpan.FromSeconds(17))
            {
                var reply=await Invoke("receipt",target,token);
                if(reply.State=="accepted") return reply;
                if(reply.State=="login") break;
                await Task.Delay(400,token);
            }
            return new PortalReply("unconfirmed");
        }

        static async Task Before(Task work,int ms,CancellationToken token)
        {
            if(await Task.WhenAny(work,Task.Delay(ms,token))!=work)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("官网登录组件响应超时。");
            }
            await work;
        }

        static async Task<T> Before<T>(Task<T> work,int ms,CancellationToken token)
        {
            await Before((Task)work,ms,token);
            return await work;
        }

        public void Dispose()
        {
            if(!closed) window.Close();
        }
#if PORT_RECOVERY_TESTS
        internal string FixtureDirectory;
        internal string NavigationResult;
#endif
    }
}
