using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;

internal sealed class ReleaseTest : IDisposable {
    readonly TcpListener proxy = new TcpListener(IPAddress.Loopback,0);
    readonly TcpListener pages = new TcpListener(IPAddress.Loopback,0);
    readonly Stopwatch clock = new Stopwatch();
    int direct, onLine, homeOnLine,handoffs,otherRequests,officialRequests;
    long first; int startRequests;
    int delayMs;
    readonly string profile;
    internal ReleaseTest(string root) {
        profile=root;
        pages.Start();proxy.Start();
        Task.Run(()=>Accept(pages));Task.Run(()=>Accept(proxy));
    }
    async Task Accept(TcpListener listener) {
        try {while(true) {
            var client=await listener.AcceptTcpClientAsync();
            var handling=Handle(client,listener==pages);
        }}catch(SocketException){}catch(ObjectDisposedException){}
    }
    async Task Handle(TcpClient incoming,bool directProxy) {
        try {using(incoming)using(var stream=incoming.GetStream()) {
            byte[] b=new byte[4096]; int n=await stream.ReadAsync(b,0,b.Length);
            if(n==0)return;
            var header=Encoding.ASCII.GetString(b,0,n);
            if(header.StartsWith("CONNECT start.codexlink.invalid:")) Interlocked.Increment(ref startRequests);
            if(directProxy)Console.WriteLine("direct: "+header.Split(' ')[1]);
            if(directProxy) {
                if(Interlocked.Increment(ref direct)==1)Interlocked.Exchange(ref first,clock.ElapsedMilliseconds);
                await Task.Delay(delayMs);
            } else {
                if(header.StartsWith("CONNECT releases.ubuntu.com:443 "))Interlocked.Increment(ref officialRequests);
                Interlocked.Increment(ref onLine);if(header.StartsWith("CONNECT download.example:443 "))Interlocked.Increment(ref otherRequests);
                if(header.StartsWith("CONNECT www.baidu.com:") || header.StartsWith("CONNECT cn.bing.com:"))Interlocked.Increment(ref homeOnLine);
            }
            var reply=Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(reply,0,reply.Length);
        }}catch(Exception){}
    }
    async Task Run(string mode,int delay) {
        delayMs=delay;
        var bin=Assembly.LoadFrom(Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,@"..\CodexLink.exe")));
        var call=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static;
        bin.GetType("CodexLink.ManagedSession").GetMethod("TryRunWatcher",call).Invoke(null,new object[]{new string[0]});
        var command=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
        var ep=bin.GetType("CodexLink.Upstream").GetMethod("Parse",call).Invoke(null,new object[]{"http://127.0.0.1:"+((IPEndPoint)proxy.LocalEndpoint).Port});
        var pageUri=new Uri("http://127.0.0.1:"+((IPEndPoint)pages.LocalEndpoint).Port);
        var edge=bin.GetType("CodexLink.EdgeSession");
        Func<object,Task<bool>> accept=plan=>Task.FromResult(Interlocked.Increment(ref handoffs)<=3);
        object[] args={ep,pageUri,profile,accept,null,true,CancellationToken.None};
        var start=edge.GetMethod("Start",call);
        var request=edge.GetMethod("PageCommand",command);
        var jobField=edge.GetProperty("Job",command);
        var cancel=new CancellationTokenSource();cancel.Cancel();args[6]=cancel.Token;
        try{await (Task)start.Invoke(null,args);throw new IOException("Cancelled launch was admitted");}
        catch(OperationCanceledException){Console.WriteLine("PASS cancelled before launch");}
        args[6]=CancellationToken.None;
        for(int n=0;n<1;n++){
            clock.Restart();
            var init=(Task)start.Invoke(null,args);await init;
            using(var instance=(IDisposable)init.GetType().GetProperty("Result").GetValue(init,null)){
                var job=jobField.GetValue(instance,null);
                var read=job.GetType().GetProperty("IsRootRunning",command);
                var opened=clock.ElapsedMilliseconds;
                var eval=(Task<Dictionary<string,object>>)request.Invoke(instance,new object[]{"Runtime.evaluate",new{expression="[document.title,document.querySelector('select').value,!!document.querySelector('input'),!!document.querySelector('img').naturalWidth].join('|')",returnByValue=true}});
                var result=(Dictionary<string,object>)(await eval)["result"];
                string label=(string)result["value"];
                if(label!="搜索与访问 · 专线助手|bing|true|true" || direct!=0)throw new IOException("unexpected page "+label);
                Console.WriteLine("PASS ready={0}ms input={1}ms pageRequests={2} state={3}",opened,clock.ElapsedMilliseconds,direct,label);
                Func<string,object,Task<Dictionary<string,object>>> page=(method,items)=>
                    (Task<Dictionary<string,object>>)request.Invoke(instance,new object[]{method,items});
                Func<string,Task<string>> inspect=async code=>{
                    var cmd=await page("Runtime.evaluate",new{expression=code,returnByValue=true});
                    var response=(Dictionary<string,object>)cmd["result"];
                    if(!response.ContainsKey("value"))throw new IOException("invalid response: "+response["description"]);
                    return response["value"].ToString();
                };
                foreach(int width in new[]{900,360}) {
                    await page("Emulation.setDeviceMetricsOverride",new{width=width,height=540,deviceScaleFactor=1,mobile=false});
                    await page("Emulation.setEmulatedMedia",new{features=new[]{new{name="prefers-color-scheme",value=width==360?"dark":"light"}}});
                    await Task.Delay(180);
                    var shot=await page("Page.captureScreenshot",new{format="png"});
                    File.WriteAllBytes(Path.Combine(profile,"edge-"+width+".png"),Convert.FromBase64String((string)shot["data"]));
                }
                string urls=await inspect("['example.org/docs','https://example.org/search?q=1','http://example.com','例子.测试','关键词 示例','javascript:alert(1)','https://name:pw@example.org','file:///a.txt'].map(x=>{try{return destination(x)?.href || 'search'}catch{return 'reject'}}).join('|')");
                Console.WriteLine(urls);
                if(urls!="https://example.org/docs|https://example.org/search?q=1|http://example.com/|https://xn--fsqu00a.xn--0zwm56d/|search|reject|reject|reject") throw new IOException("URL classification");
                string buttons=await inspect("['site.example','中文 查询'].map(x=>{const f=document.querySelector('input');f.value=x; f.dispatchEvent(new Event('input')); return document.querySelector('button').textContent}).join('|')");
                if(buttons!="访问|搜索")throw new IOException("button labels "+buttons);
                Console.WriteLine("PASS URL, IDN, keywords, dangerous schemes, button and snapshots");
                for(int i=0;i<2;i++){
                    await page("Page.navigate",new{url="https://mirrors.tuna.tsinghua.edu.cn/ubuntu-releases/24.04.5/ubuntu-24.04.5-live-server-amd64.iso"});
                    if(handoffs!=i+1)throw new IOException("handoff not acknowledged "+handoffs);
                }
                await page("Page.navigate",new{url="https://releases.ubuntu.com/24.04.5/ubuntu-24.04.5-live-server-amd64.iso"});
                if(handoffs!=3 || direct!=0)throw new IOException("official on handoff "+handoffs);
                Console.WriteLine("PASS acknowledges two mirror requests and an official URL without page-network fallback");
                await (Task)edge.GetMethod("NewTab",command).Invoke(instance,null);
                await Task.Delay(700);
                var targets=(System.Collections.IList)(await page("Target.getTargets",new{}))["targetInfos"];
                var titles=targets.Cast<Dictionary<string,object>>().Where(x=>(string)x["type"]=="page").Select(x=>x["title"].ToString()).ToArray();
                Console.WriteLine("tabs="+String.Join(" | ",titles));
                if(titles.Count(t=>t=="搜索与访问 · 专线助手")!=2)throw new IOException("second start tab failed");
                Console.WriteLine("PASS second tab is local");
                await page("Page.navigate",new{url="https://releases.ubuntu.com/24.04.5/ubuntu-24.04.5-live-server-amd64.iso"});
                if(handoffs!=4 || officialRequests==0 || direct!=0)throw new IOException("refused handoff failed to fall back");
                Console.WriteLine("PASS declined UI handoff preserves browser request through protected route");
                await page("Page.navigate",new{url="https://download.example/docs"});
                if(otherRequests==0 || direct!=0)throw new IOException("other site did not take protected route");
                Console.WriteLine("PASS non-allowlisted host followed isolated protected route");
                try{await (Task)request.Invoke(instance,new object[]{"Browser.close",new{}});}catch(IOException){}
                for(int i=0;i<140 && (bool)read.GetValue(job,null);i++)await Task.Delay(50);
                if((bool)read.GetValue(job,null))throw new IOException("Edge stuck on close");
                Console.WriteLine("PASS root closed");
            }
        }
    }
    public void Dispose(){proxy.Stop();pages.Stop();}
    public static int Main(string[] args){
        AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto",false);
        AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions",false);

        try {using(var sample=new ReleaseTest(Path.GetFullPath(args[0]))){sample.Run(args[1],Int32.Parse(args[2])).GetAwaiter().GetResult();}return 0;}
        catch(Exception ex){Console.WriteLine(ex.GetBaseException().ToString());return 1;}
    }
}
