using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal static class DownloadCommand
    {
        const string Usage="CodexLink.exe --download <https-url> --output <absolute-file-path> [--sha256 <hex>]";
        internal static bool TryCommand(string[] args)
        {
            if(args.Length==0 || (args[0]!="--download" && args[0]!="--download-help"))return false;
            Environment.ExitCode=1;
            try {
                using(var stdout=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true}) {
                    var json=new JavaScriptSerializer();
                    Environment.ExitCode=Execute(args,obj=>stdout.WriteLine(json.Serialize(obj)),DirectDownload.Fetch).GetAwaiter().GetResult();
                }
            } catch(IOException){}
            return true;
        }
        internal delegate Task FetchFile(DownloadPlan plan,string destination,CancellationToken token,IProgress<string> status,
            Uri origin,Uri files,string digest,bool overwrite);

        internal static async Task<int> Execute(string[] args,Action<object> emit,FetchFile fetch)
        {
            if(args[0]=="--download-help") {
                emit(new {stage="help",usage=Usage,format="UTF-8 JSONL",overwrite=false,requires="running service"});return 0;
            }
            string sha=null,path;
            DownloadPlan plan;
            try {
                if((args.Length!=4 && args.Length!=6) || args[2]!="--output" || (args.Length==6 &&
                    (args[4]!="--sha256" || !Regex.IsMatch(args[5],@"\A[0-9a-fA-F]{64}\z")))) throw new ArgumentException(Usage);
                if(args.Length==6)sha=args[5];
                plan=DownloadPlan.FromLink(args[1]);
                string input=args[3];
                if(!Regex.IsMatch(input,@"\A[A-Za-z]:[\\/]") || input.IndexOf(':',2)>=0 ||
                    input!=input.TrimEnd() || input.EndsWith(".",StringComparison.Ordinal) ||
                    Regex.IsMatch(input,@"(?i)[\\/](?:con|aux|prn|nul|com[1-9]|lpt[1-9])(?:\.|[\\/]|$)"))
                    throw new ArgumentException("请指定本地文件的绝对路径。");
                path=Path.GetFullPath(input);
                if(Path.GetFileName(path).Length==0 || !Directory.Exists(Path.GetDirectoryName(path)))
                    throw new ArgumentException("请选择已存在的目录并指定文件名。");
                if(File.Exists(path) || Directory.Exists(path))throw new ArgumentException("目标已存在，不会覆盖。");
            }
            catch(Exception ex){emit(new{stage="error",code=2,message=ex is ArgumentException?ex.Message:"文件路径或参数无效。"});return 2;}
            var meter=new DownloadMeter();
            Action<DownloadMeter.Reading> progress=r=>emit(new{stage=r.Stage,route=r.Route,bytes=r.Bytes,
                totalBytes=r.Total<0?(long?)null:r.Total,percent=r.Percent,bytesPerSecond=(long)r.Rate,etaSeconds=r.SecondsLeft,
                sha256=r.Stage=="complete"?r.Sha256:null,verified=r.Stage=="complete" && r.Verified,
                output=r.Stage=="complete"?path:null,message=r.Message});
            bool started=false;
            try {
                emit(new{stage="connecting",message="正在连接专线助手…"});
                await DownloadChannel.WithService(async (origin,files,stop)=>{
                    started=true;
                    using(var cancel=CancellationTokenSource.CreateLinkedTokenSource(stop)){
                        var job=fetch(plan,path,cancel.Token,meter,origin,files,sha,false);
                        Exception outputError=null;
                        try{
                            while(!job.IsCompleted){
                                var reading=meter.Sample();
                                if(reading.Stage!="complete")progress(reading);
                                if(await Task.WhenAny(job,Task.Delay(500)).ConfigureAwait(false)==job)break;
                            }
                        } catch(Exception e){outputError=e;cancel.Cancel();}
                        await job.ConfigureAwait(false);
                        if(outputError!=null)throw outputError;
                    }
                }).ConfigureAwait(false);
                progress(meter.Sample());return 0;
            }
            catch(Exception e) {
                int code=!started?3:(e is CryptographicException || e is DownloadDigestConflict)?4:1;
                string message=code==3?"下载通道不可用，请先开启新版专线服务或稍后重试。":
                    code==4?"SHA-256 校验失败，文件未发布。":e is OperationCanceledException?"服务已关闭，下载已取消。":
                    e is IOException?e.Message:"下载失败，请检查链接、专线状态和保存权限。";
                emit(new{stage="error",code=code,message=message});return code;
            }
        }
    }
}
