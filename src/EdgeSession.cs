using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class EdgeSession : IDisposable
    {
        readonly BrowserPipe pipe=new BrowserPipe();
        readonly CancellationTokenSource life=new CancellationTokenSource();
        readonly EdgePages pages;
        string startAddress;
        readonly Func<DownloadPlan,Task<bool>> download;
        readonly SemaphoreSlim pageSlots=new SemaphoreSlim(4);
        readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> mainFrames=new System.Collections.Concurrent.ConcurrentDictionary<string,string>();
        readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> readyTabs=new System.Collections.Concurrent.ConcurrentDictionary<string,string>();
        readonly TaskCompletionSource<string> firstPage=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedSession browser;
        int count;
        internal int DirectPages {get{return Volatile.Read(ref count);}}
        internal ManagedSession Job {get{return browser.Job;}}

        EdgeSession(Uri pages,Func<DownloadPlan,Task<bool>> download){this.pages=new EdgePages(pages);this.download=download;}
        internal static string Locate()
        {
            foreach(var folder in new[]{Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.ProgramFiles})
            {
                string path=Path.Combine(Environment.GetFolderPath(folder),"Microsoft","Edge","Application","msedge.exe");
                if(File.Exists(path) && String.Equals(FileVersionInfo.GetVersionInfo(path).OriginalFilename,"msedge.exe",StringComparison.OrdinalIgnoreCase))return path;
                if(File.Exists(path) && FileVersionInfo.GetVersionInfo(path).ProductName=="Microsoft Edge")return path;
            }
            throw new FileNotFoundException("请安装 Microsoft Edge 后再打开直连窗口。");
        }

        internal static async Task<EdgeSession> Start(Upstream line,Uri pages,string root,Func<DownloadPlan,Task<bool>> download,
            string initial=null,bool headless=false,CancellationToken stop=default(CancellationToken))
        {
            stop.ThrowIfCancellationRequested();
            string edge=Locate();
            var profile=Directory.CreateDirectory(Path.Combine(root,"apps","edge-public","profile")).FullName;
            const int profileInUse=21;
            for(int attempt=0; ;attempt++)
            {
                var view=new EdgeSession(pages,download);
                bool ready=false;
                try
                {
                    IOException failure;
                    try
                    {
                        await view.Open(line,edge,profile,initial,headless,stop).ConfigureAwait(false);
                        stop.ThrowIfCancellationRequested();
                        ready=true;
                        return view;
                    }
                    catch(OperationCanceledException)
                    {
                        stop.ThrowIfCancellationRequested();
                        throw new IOException("直连 Edge 启动超时，请重试。");
                    }
                    catch(IOException error) {failure=error;}
                    stop.ThrowIfCancellationRequested();
                    if(view.browser==null || view.firstPage.Task.IsCompleted)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    // Edge closes its pipes just before publishing the process exit code.
                    for(int i=0;i<8 && view.Job.IsRootRunning;i++)
                        await Task.Delay(25,stop).ConfigureAwait(false);
                    int? code=view.Job.RootExitCode;
                    if(code!=profileInUse)
                        throw new IOException(code.HasValue ? "Edge 启动失败（退出码 "+code.Value+"）。"+failure.Message : failure.Message);
                    if(attempt!=0)throw new IOException("直连 Edge 的专用窗口仍在关闭，请稍后再试。");
                }
                finally {if(!ready)view.Dispose();}
                await Task.Delay(800,stop).ConfigureAwait(false);
            }
        }

        async Task Open(Upstream line,string edge,string profile,string initial,bool headless,CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            pipe.Event+=OnEvent;
            browser=RoutedSession.StartBrowser(line,proxy=>{
                // Use our own bound loopback address so Edge's speculative connect stays local.
                // Fetch supplies the document in memory. No additional web server is needed.
                startAddress=new Uri(proxy,"/start").AbsoluteUri;
                string args="--edge-skip-compat-layer-relaunch --user-data-dir=\""+profile+"\" --proxy-server=socks5://127.0.0.1:"+proxy.Port+
                    " --disable-quic --force-webrtc-ip-handling-policy=disable_non_proxied_udp --disable-extensions --disable-sync"+
                    " --no-first-run --no-default-browser-check --disable-background-networking --disable-background-mode --inprivate --new-window "+
                    (headless?"--headless=new ":"")+"about:blank";
                var environment=Route.BrowserEnvironment(proxy);
                environment["__COMPAT_LAYER"]=null;
                return pipe.Launch(edge,args,Path.GetDirectoryName(edge),environment);
            });
            using(stop.Register(pipe.Dispose))
            {
                await pipe.Call("Target.setAutoAttach",new{autoAttach=true,waitForDebuggerOnStart=true,flatten=true,
                    filter=new object[]{new{type="page",exclude=false},new{exclude=true}}}).ConfigureAwait(false);
                if(await Task.WhenAny(firstPage.Task,Task.Delay(12000,stop)).ConfigureAwait(false)!=firstPage.Task)
                    throw new IOException("Edge 专用窗口未就绪，请关闭上次的专用窗口后重试。");
                string session=await firstPage.Task.ConfigureAwait(false);
                var result=await pipe.Call("Page.navigate",new{url=initial??startAddress},session).ConfigureAwait(false);
                if(initial==null && BrowserPipe.Text(result,"errorText")!=null)
                    throw new IOException("Edge 搜索页未能打开，请重试。");
            }
        }

        async void OnEvent(string method,string session,Dictionary<string,object> data)
        {
            try
            {
                if(method=="Target.attachedToTarget")
                {
                    session=BrowserPipe.Text(data,"sessionId");
                    string target=BrowserPipe.Text(BrowserPipe.Object(data,"targetInfo"),"targetId");
                    if(target!=null)mainFrames[session]=target;
                    var patterns=EdgePages.Hosts.Select(host=>"https://"+host+"/*")
                        .Concat(new[]{startAddress,"https://releases.ubuntu.com/*","https://static.rust-lang.org/dist/*",
                            "https://files.pythonhosted.org/packages/*"})
                        .Select(pattern=>new{urlPattern=pattern,resourceType="Document",requestStage="Request"}).ToArray();
                    Exception failure=null;
                    try{
                        await Task.WhenAll(pipe.Call("Page.enable",new{},session),
                            pipe.Call("Fetch.enable",new{patterns=patterns},session)).ConfigureAwait(false);
                    }
                    catch(Exception error){failure=error;}
                    await pipe.Call("Runtime.runIfWaitingForDebugger",new{},session).ConfigureAwait(false);
                    if(failure!=null)firstPage.TrySetException(failure);
                    else {
                        if(target!=null && mainFrames.ContainsKey(session))readyTabs[target]=session;
                        firstPage.TrySetResult(session);
                    }
                }
                else if(method=="Page.frameNavigated")
                {
                    var frame=BrowserPipe.Object(data,"frame");
                    if(frame!=null && !frame.ContainsKey("parentId")) mainFrames[session]=BrowserPipe.Text(frame,"id");
                }
                else if(method=="Target.detachedFromTarget")
                {
                    string old,unused;
                    string detached=BrowserPipe.Text(data,"sessionId");
                    if(detached!=null && mainFrames.TryRemove(detached,out old) && old!=null)readyTabs.TryRemove(old,out unused);
                }
                else if(method=="Fetch.requestPaused") await Navigate(session,data).ConfigureAwait(false);
            }
            catch(Exception e){if(method=="Target.attachedToTarget")firstPage.TrySetException(e);}
        }

        async Task Navigate(string session,Dictionary<string,object> data)
        {
            string id=BrowserPipe.Text(data,"requestId");
            var request=BrowserPipe.Object(data,"request");
            if(BrowserPipe.Text(request,"url")==startAddress)
            {
                // The local page never falls through to a network request, even on a resource error.
                try
                {
                    string main;
                    if(BrowserPipe.Text(request,"method")=="GET" && mainFrames.TryGetValue(session,out main) &&
                        main==BrowserPipe.Text(data,"frameId"))
                    {
                        await pipe.Call("Fetch.fulfillRequest",EdgePages.StartResponse(id),session).ConfigureAwait(false);
                        return;
                    }
                }
                catch(Exception) {if(life.IsCancellationRequested)return;}
                await pipe.Call("Fetch.failRequest",new{requestId=id,errorReason="BlockedByClient"},session).ConfigureAwait(false);
                return;
            }
            bool handled=false;
            try{handled=await TryPublicNavigation(id,session,data).ConfigureAwait(false);}
            catch(Exception){if(life.IsCancellationRequested)return;}
            if(!handled && !life.IsCancellationRequested)
                await pipe.Call("Fetch.continueRequest",new{requestId=id},session).ConfigureAwait(false);
        }

        async Task<bool> TryPublicNavigation(string id,string session,Dictionary<string,object> data)
        {
            var request=BrowserPipe.Object(data,"request");
            Uri url;
            if(!EdgePages.Anonymous(request) || !Uri.TryCreate(BrowserPipe.Text(request,"url"),UriKind.Absolute,out url)) return false;
            var file=EdgePages.MirrorFile(url);
            if(file==null && url.Host!=EdgePages.Mirror && url.Query=="" && url.Fragment==""){
                try {var official=DownloadPlan.Parse(url.AbsoluteUri);if(official.Mirror!=null)file=official;}
                catch(ArgumentException){}
            }
            if(file==null && !EdgePages.PublicPage(url)) return false;
            string main;
            if(!mainFrames.TryGetValue(session,out main) || main!=BrowserPipe.Text(data,"frameId")) return false;
            if(file!=null)
            {
                if(download==null || !await download(file).ConfigureAwait(false))return false;
                await pipe.Call("Fetch.fulfillRequest",new{requestId=id,responseCode=204},session).ConfigureAwait(false);
                return true;
            }
            if(!pageSlots.Wait(0)) return false;
            EdgePages.Page page;
            try {page=await pages.Read(url,life.Token).ConfigureAwait(false);}
            finally {pageSlots.Release();}
            if(page==null) return false;
            await pipe.Call("Fetch.fulfillRequest",new{requestId=id,responseCode=200,responseHeaders=page.Headers,body=page.Body},session).ConfigureAwait(false);
            Interlocked.Increment(ref count);
            return true;
        }
        internal async Task NewTab()
        {
            life.Token.ThrowIfCancellationRequested();
            // Enable interception before navigating. Creating a target directly at the local address races Fetch.enable.
            var result=await pipe.Call("Target.createTarget",new{url="about:blank"}).ConfigureAwait(false);
            string id=BrowserPipe.Text(result,"targetId");
            if(String.IsNullOrEmpty(id)) throw new IOException("未能新建 Edge 标签页，请在 Edge 中按 Ctrl+L 输入网址。");
            string session;
            var wait=Stopwatch.StartNew();
            while(!readyTabs.TryGetValue(id,out session)) {
                if(wait.ElapsedMilliseconds>=5000)throw new IOException("新标签页尚未就绪，请在 Edge 地址栏输入网址。");
                await Task.Delay(25,life.Token).ConfigureAwait(false);
            }
            var nav=await pipe.Call("Page.navigate",new{url=startAddress},session).ConfigureAwait(false);
            if(BrowserPipe.Text(nav,"errorText")!=null)throw new IOException("起始页加载失败，请在 Edge 地址栏输入网址。");
            await pipe.Call("Target.activateTarget",new{targetId=id}).ConfigureAwait(false);
            await pipe.Call("Page.bringToFront",new{},session).ConfigureAwait(false);
        }

        internal Task<Dictionary<string,object>> PageCommand(string method,object args)
        {return pipe.Call(method,args,firstPage.Task.GetAwaiter().GetResult());}
        public void Dispose()
        {
            life.Cancel();
            try {if(browser!=null)browser.Dispose();}
            finally {pipe.Dispose();pages.Dispose();}
        }
    }
}
