using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using CodexLink;

internal static partial class DownloadChecks
{
    static string Hash(byte[] data){using(var hash=SHA256.Create())return BitConverter.ToString(hash.ComputeHash(data)).Replace("-","").ToLowerInvariant();}
    static readonly byte[] payload=new byte[1024*1024];
    sealed class SlowFile:MemoryStream {
        internal SlowFile(byte[] content):base(content){}
        public override async Task<int> ReadAsync(byte[] b,int off,int count,CancellationToken token) {
            await Task.Delay(60,token);
            return await base.ReadAsync(b,off,count,token);
        }
    }
    static async Task FakeBody(Uri url,string file,string expected,CancellationToken token,Uri proxy,bool redirects,DownloadMeter meter) {
        using(var idle=CancellationTokenSource.CreateLinkedTokenSource(token))
        using(var source=new SlowFile(redirects?payload:new byte[777])) {
            long size=url.AbsolutePath=="/unknown.bin"?-1:url.AbsolutePath=="/short.bin"?payload.Length+1:source.Length;
            await DirectDownload.Copy(source,file,size,expected,idle,token,meter);
        }
    }
    static async Task Fetch(string name,bool mirror,bool fail,bool stop,bool exists) {
        var path=FilePath(name+".bin");
        var meter=new DownloadMeter();
        if(exists)File.WriteAllText(path,"existing");
        var plan=mirror?DownloadPlan.FromLink(iso):DownloadPlan.FromLink("https://download.example/"+name+".bin");
        var endpoint=new Uri("http://127.0.0.1:1");
        using(var cancel=new CancellationTokenSource()){
            var job=DirectDownload.Save(plan,path,cancel.Token,meter,endpoint,endpoint,
                name=="mismatch"?new string('0',64):Hash(payload),false,mirror,FakeBody);
            await Task.Delay(360);
            var mid=meter.Sample();
            Check(mid.Rate>0 && mid.Bytes>0 && mid.Bytes<payload.Length && mid.Percent.HasValue==(name!="unknown"), name+" speed and progress");
            if(stop)cancel.Cancel();
            bool failed=false;
            try{await job;}
            catch(Exception ex){if(!(ex is OperationCanceledException || ex is IOException || ex is CryptographicException))throw;failed=true;}
            Check(fail==failed,name+" outcome");
            if(failed) Check(exists?File.ReadAllText(path)=="existing":!File.Exists(path),name+" target unchanged");
            else Check(Hash(File.ReadAllBytes(path))==Hash(payload) && meter.Sample().Percent==100 &&
                meter.Sample().Verified && meter.Sample().Route=="origin",name+" verified content");
            Check(!Directory.EnumerateFiles(root,"*.part").Any(),name+" cleanup");
        }
    }
    static async Task Network() {
        for(int i=0;i<payload.Length;i++)payload[i]=(byte)(i%181);
        await Fetch("success",false,false,false,false);
        await Fetch("unknown",false,false,false,false);
        await Fetch("fallback",true,false,false,false);
        await Fetch("mismatch",false,true,false,false);
        await Fetch("short",false,true,false,false);
        await Fetch("cancel",false,true,true,false);
        await Fetch("collision",false,true,false,true);
        using(var channel=new DownloadChannel()){
            var endpoint=new Uri("http://127.0.0.1:1");
            int pid=Process.GetCurrentProcess().Id;
            bool available=true;
            channel.Start(endpoint,endpoint,()=>available);
            Check(!channel.Allows(pid),"access denied without lease");
            Check(!channel.Active,"no task at idle");
            var rows=new List<string>();
            var json=new JavaScriptSerializer();
            var output=FilePath("harness.bin");
            int result=await DownloadCommand.Execute(new[]{"--download","https://download.example/harness.bin","--output",output},o=>rows.Add(json.Serialize(o)),
                (plan,path,stop,status,origin,files,digest,overwrite)=>{
                    Check(channel.Active && channel.Allows(pid) && origin==endpoint && files==endpoint && !overwrite,"lease active");
                    return DirectDownload.Save(plan,path,stop,status,origin,files,digest,overwrite,false,FakeBody);
                });
            Check(result==0 && rows.Any(s=>s.Contains("\"stage\":\"transfer\"")) &&
                rows.Last().Contains("\"stage\":\"complete\"") && rows.Last().Contains(Hash(payload)),"Harness JSONL and final SHA");
            File.WriteAllLines(FilePath("receipt.jsonl"),rows);
            await Task.Delay(150);
            Check(!channel.Allows(pid),"lease revoked");
            for(int i=0;i<8;i++){
                await DownloadChannel.WithService((a,b,stop)=>{
                    if(!channel.Allows(pid))throw new IOException("request denied");
                    return Task.FromResult(0);
                });
                await Task.Delay(55);
            }
            Check(!channel.Allows(pid),"reuse beyond pipe capacity");
            available=false;
            try {await DownloadChannel.WithService((a,b,stop)=>Task.FromResult(0));throw new Exception("paused service still available");}
            catch(InvalidOperationException){Console.WriteLine("PASS paused service rejected client");}
            available=true;
            string target=FilePath("lost.bin");
            var job=DownloadCommand.Execute(new[]{"--download","https://download.example/file.bin","--output",target},o=>rows.Add(json.Serialize(o)),
                (plan,path,stop,status,origin,files,digest,overwrite)=>
                    DirectDownload.Save(plan,path,stop,status,origin,files,digest,overwrite,false,FakeBody));
            await Task.Delay(315);channel.Dispose();
            Check(await job==1 && !File.Exists(target) && !Directory.EnumerateFiles(root,"*.part").Any(),"service loss cancels and cleans up");
        }
    }
    // Both sides run from this test executable. No public host, system proxy or production pipe is used.
    static int Host() {
        using(var service=new DownloadChannel()) {
            var loopback=new Uri("http://127.0.0.1:1");
            service.Start(loopback,loopback,()=>true);
            Console.WriteLine("READY");
            string command;
            while((command=Console.ReadLine())!=null && command!="stop") {
                int pid;
                if(Int32.TryParse(command,out pid))Console.WriteLine(service.Allows(pid)?"LEASED":"DENIED");
            }
        }
        return 0;
    }
    static int Client(string output) {
        var json=new JavaScriptSerializer();
        Console.OutputEncoding=new UTF8Encoding(false);
        return DownloadCommand.Execute(new[]{"--download","https://download.example/fixture.bin","--output",output},
            o=>Console.WriteLine(json.Serialize(o)),(plan,path,stop,status,origin,files,digest,overwrite)=>
                DirectDownload.Save(plan,path,stop,status,origin,files,digest,overwrite,false,FakeBody)).GetAwaiter().GetResult();
    }
    [STAThread] public static int Main(string[] args){
        if(ManagedSession.TryRunWatcher(args))return Environment.ExitCode;
        if(args.Length==1 && args[0]=="--local-service")return Host();
        if(args.Length==2 && args[0]=="--local-client")return Client(args[1]);
        try {
            root=Directory.CreateDirectory(Path.GetFullPath(args[0])).FullName;
            BundledLibraries.Register();
            Visual();
            Task.Run(()=>Network()).GetAwaiter().GetResult();
            return 0;
        } catch(Exception e){Console.WriteLine("FAIL "+e);return 1;}
    }
}
