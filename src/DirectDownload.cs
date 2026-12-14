using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal sealed class DownloadPlan
    {
        internal Uri Origin,Mirror,Manifest;
        internal string Kind,FileName;
        internal static DownloadPlan FromLink(string input)
        {
            var plan=Parse(input);
            return EdgePages.MirrorFile(plan.Origin)??plan;
        }
        internal static bool PublicHost(Uri url)
        {
            if(url==null || !url.IsAbsoluteUri || url.Scheme!="https" || !url.IsDefaultPort ||
                url.UserInfo.Length!=0 || url.HostNameType!=UriHostNameType.Dns || url.IsLoopback) return false;
            string host=url.IdnHost.TrimEnd('.');
            return host.Contains(".") && !Regex.IsMatch(host,@"\.(localhost|local|lan|internal|home\.arpa)\z",RegexOptions.IgnoreCase);
        }
        internal static DownloadPlan Parse(string input)
        {
            Uri url;
            if(!Uri.TryCreate(input,UriKind.Absolute,out url) || !PublicHost(url))
                throw new ArgumentException("请输入公开文件的 HTTPS 链接。");
            var file=Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath));
            if(String.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || file.EndsWith(".",StringComparison.Ordinal) ||
                file!=file.TrimEnd() || Regex.IsMatch(file,@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",RegexOptions.IgnoreCase))
                throw new ArgumentException("链接需要包含可保存的文件名。");
            var plan=new DownloadPlan {Origin=url,FileName=file,Kind="公开文件"};
            // Only map public release paths. Never copy a token, user identifier or arbitrary path to a mirror.
            if(url.Query.Length>0 || url.Fragment.Length>0 || !Regex.IsMatch(url.AbsolutePath,@"\A/[A-Za-z0-9./_+-]+\z")) return plan;
            if(url.Host=="static.rust-lang.org" && Regex.IsMatch(url.AbsolutePath,@"\A/dist/(?:[0-9]{4}-[0-9]{2}-[0-9]{2}/)?[a-zA-Z0-9._+-]+\.tar\.(?:xz|gz)\z"))
            {
                plan.Kind="Rust 官方发行文件";
                plan.Mirror=new Uri("https://mirrors.tuna.tsinghua.edu.cn/rustup"+url.AbsolutePath);
                plan.Manifest=new Uri(url.AbsoluteUri+".sha256");
            }
            if(url.Host=="releases.ubuntu.com" && Regex.IsMatch(url.AbsolutePath,@"\A/[a-z0-9.-]+/ubuntu-[a-z0-9.-]+\.iso\z"))
            {
                plan.Kind="Ubuntu 官方发行镜像";
                plan.Mirror=new Uri("https://mirrors.tuna.tsinghua.edu.cn/ubuntu-releases"+url.AbsolutePath);
                plan.Manifest=new Uri(url,"SHA256SUMS");
            }
            if(url.Host=="files.pythonhosted.org" && Regex.IsMatch(url.AbsolutePath,@"\A/packages/[0-9a-f]{2}/[0-9a-f]{2}/[0-9a-f]{48,64}/[A-Za-z0-9._+-]+\.whl\z"))
            {
                var wheel=Regex.Match(file,@"\A([A-Za-z0-9._]+)-([A-Za-z0-9.+!_]+)-[^/]+\.whl\z");
                if(wheel.Success)
                {
                    plan.Kind="PyPI 公开发行文件";
                    plan.Mirror=new Uri("https://mirrors.tuna.tsinghua.edu.cn/pypi/web"+url.AbsolutePath);
                    plan.Manifest=new Uri("https://pypi.org/pypi/"+wheel.Groups[1].Value+"/"+wheel.Groups[2].Value+"/json");
                }
            }
            return plan;
        }
    }

    internal sealed class DownloadDigestConflict:IOException
    {
        internal DownloadDigestConflict():base("官方索引和文件摘要不一致，下载已停止。"){}
    }

    internal static class DirectDownload
    {
        static HttpWebRequest Request(Uri url,string method)
        {
            var request=(HttpWebRequest)WebRequest.Create(url);
            request.Proxy=null; request.Method=method; request.AllowAutoRedirect=false;
            request.KeepAlive=false; request.UserAgent="CodexLink/2.1";
            request.UseDefaultCredentials=false;
            return request;
        }

        internal static async Task<long?> Head(Uri url,CancellationToken token,Uri proxy=null)
        {
            if(proxy==null) return null;
            var timer=Stopwatch.StartNew();
            using(var stop=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                stop.CancelAfter(3500);
                var request=Request(url,"HEAD");
                if(proxy!=null) request.Proxy=new WebProxy(proxy,false);
                using(stop.Token.Register(request.Abort))
                {
                    try { using(var reply=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                        return (int)reply.StatusCode/100==2 ? (long?)timer.ElapsedMilliseconds : null; }
                    catch(WebException e){if(e.Response!=null)e.Response.Dispose();token.ThrowIfCancellationRequested();return null;}
                }
            }
        }

        internal static async Task<string> OfficialDigest(DownloadPlan plan,CancellationToken token,Uri verificationProxy=null)
        {
            if(plan.Manifest==null || verificationProxy==null) return null;
            using(var stop=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                stop.CancelAfter(14000);
                var request=Request(plan.Manifest,"GET");
                request.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
                if(plan.Manifest.Host=="pypi.org") request.Accept="application/json";
                if(verificationProxy!=null) request.Proxy=new WebProxy(verificationProxy,false);
                using(stop.Token.Register(request.Abort))
                try
                {
                    using(var reply=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    using(var reader=new StreamReader(reply.GetResponseStream(),Encoding.ASCII))
                    {
                        int maximum=plan.Manifest.Host=="pypi.org" ? 524288 : 65536;
                        if(reply.StatusCode!=HttpStatusCode.OK || reply.ContentLength>maximum) return null;
                        var buffer=new char[maximum+1]; int count=0,n;
                        while(count<buffer.Length && (n=await reader.ReadAsync(buffer,count,buffer.Length-count).ConfigureAwait(false))>0) count+=n;
                        if(count==buffer.Length) return null;
                        string manifest=new string(buffer,0,count);
                        if(plan.Manifest.Host=="pypi.org") {
                            var json=new JavaScriptSerializer {MaxJsonLength=maximum};
                            var record=json.Deserialize<Dictionary<string,object>>(manifest);
                            object urls;
                            if(record==null || !record.TryGetValue("urls",out urls) || !(urls is System.Collections.IList)) return null;
                            foreach(var item in (System.Collections.IList)urls) {
                                var row=item as Dictionary<string,object>;object url,digests,hash;
                                if(row==null || !row.TryGetValue("url",out url) || !Object.Equals(url,plan.Origin.AbsoluteUri) ||
                                    !row.TryGetValue("digests",out digests) || !(digests is Dictionary<string,object>)) continue;
                                if(((Dictionary<string,object>)digests).TryGetValue("sha256",out hash) && hash is string &&
                                    Regex.IsMatch((string)hash,@"\A[a-fA-F0-9]{64}\z")) return (string)hash;
                            }
                            return null;
                        }
                        foreach(var line in manifest.Split('\n'))
                        {
                            var match=Regex.Match(line.Trim(),@"\A([a-fA-F0-9]{64})(?:\s+\*?(.+))?\z");
                            if(match.Success && (match.Groups[2].Value==plan.FileName ||
                                (!match.Groups[2].Success && plan.Origin.Host=="static.rust-lang.org"))) return match.Groups[1].Value;
                        }
                        return null;
                    }
                }
                catch(WebException e){if(e.Response!=null)e.Response.Dispose();token.ThrowIfCancellationRequested();return null;}
                catch(IOException){token.ThrowIfCancellationRequested();return null;}
                catch(ArgumentException){return null;}
                catch(InvalidOperationException){return null;}
            }
        }

        internal static async Task<string> AiChoice(string kind,long? origin,long? mirror,CancellationToken token,Action<string> unavailable=null,int budgetMs=16000)
        {
            var json=new JavaScriptSerializer();
            var content=json.Serialize(new {fileClass=kind,originViaLineMs=origin,verifiedMirrorDirectMs=mirror});
            var messages=new[]{new {role="system",content="为已核验的公开文件选择下载渠道。origin 代表专线原址，mirror 代表可校验镜像直连。按给出的实测耗时和可用性选择，只回复 origin 或 mirror。"},
                new {role="user",content=content}};
            return await Ask(messages,token,budgetMs,unavailable).ConfigureAwait(false);
        }

        internal static async Task<string> Ask(object messages,CancellationToken token,int budgetMs=5000,Action<string> unavailable=null)
        {
            var json=new JavaScriptSerializer();
            using(var bounded=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                bounded.CancelAfter(budgetMs);
                try
                {
                    string payload=await VaultRepairClient.InvokeAsync("use_credential",new {name="Deepseek",operation="文本对话",
                        arguments=new {model="deepseek-flash",messages=messages,max_tokens=192}},bounded.Token).ConfigureAwait(false);
                    var fields=json.Deserialize<Dictionary<string,object>>(payload);
                    object answer;
                    if(fields!=null && fields.TryGetValue("text",out answer)) {
                        string vote=(answer as string??"").Trim().Trim('`','"','.','。').Trim().ToLowerInvariant();
                        if(vote=="origin" || vote=="mirror" || vote=="ipv4" || vote=="ipv6" || vote=="offer" || vote=="keep") return vote;
                    }
                }
                catch(RepairAiException e) {
                    token.ThrowIfCancellationRequested();
                    if(unavailable!=null) unavailable(e.Kind=="vault_locked" ? "保险库未连接或已锁定" :
                        e.Kind=="vault_permission" ? "保险库未授权文本对话" : "AI 暂不可用（"+e.Kind+"）");
                    return null;
                }
                catch(Exception){token.ThrowIfCancellationRequested();}
                if(unavailable!=null) unavailable(bounded.IsCancellationRequested ? "AI 响应超时" : "AI 未返回可用选择");
                return null;
            }
        }

        internal static bool UseMirror(string vote,string digest,long? origin,long? mirror)
        {
            return digest!=null && Regex.IsMatch(digest,@"\A[a-fA-F0-9]{64}\z") && mirror.HasValue &&
                (!origin.HasValue || vote=="mirror" || (vote!="origin" && mirror.Value<origin.Value));
        }

        internal const long LargeFile=8L*1024*1024;
        internal static bool CompareWithAi(long origin,long? mirror)
        {
            return mirror.HasValue && Math.Abs(origin-mirror.Value)<Math.Max(150,Math.Min(origin,mirror.Value)/4);
        }
        internal static async Task<long> SizeThroughLine(Uri url,Uri line,CancellationToken token)
        {
            if(line==null) return -1;
            var request=Request(url,"HEAD");request.Proxy=new WebProxy(line,false);
            using(var stop=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(stop.Token.Register(request.Abort)){
                stop.CancelAfter(9000);
                try {using(var reply=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    return reply.StatusCode==HttpStatusCode.OK?reply.ContentLength:-1;}
                catch(WebException e){if(e.Response!=null)e.Response.Dispose();token.ThrowIfCancellationRequested();return -1;}
            }
        }

        internal static async Task Fetch(DownloadPlan plan,string destination,CancellationToken token,IProgress<string> status,Uri verificationProxy=null,Uri artifactProxy=null,string requiredDigest=null,bool overwrite=true)
        {
            if(verificationProxy==null) throw new IOException("专线尚未就绪，下载已暂停。");
            if(requiredDigest!=null && !Regex.IsMatch(requiredDigest,@"\A[a-fA-F0-9]{64}\z"))
                throw new CryptographicException("文件摘要格式不正确。");
            token.ThrowIfCancellationRequested();
            string trusted=null;
            bool useMirror=false;
            status.Report("正在经专线核实文件来源…");
            var sizeTiming=Stopwatch.StartNew();
            if(plan.Mirror!=null && artifactProxy!=null && await SizeThroughLine(plan.Origin,verificationProxy,token).ConfigureAwait(false)>=LargeFile){
                long originMs=sizeTiming.ElapsedMilliseconds;
                trusted=await OfficialDigest(plan,token,verificationProxy).ConfigureAwait(false);
                if(trusted!=null && Regex.IsMatch(trusted,@"\A[a-fA-F0-9]{64}\z") &&
                    (requiredDigest==null || String.Equals(requiredDigest,trusted,StringComparison.OrdinalIgnoreCase))){
                    var mirrorMs=await Head(plan.Mirror,token,artifactProxy).ConfigureAwait(false);
                    status.Report("已确认公开大文件，正在选择下载来源…");
                    string vote=CompareWithAi(originMs,mirrorMs) ? await AiChoice(plan.Kind,originMs,mirrorMs,token,null,1500).ConfigureAwait(false):null;
                    useMirror=UseMirror(vote,trusted,originMs,mirrorMs);
                }
            }
            if(requiredDigest!=null && trusted!=null && !String.Equals(requiredDigest,trusted,StringComparison.OrdinalIgnoreCase))
                throw new DownloadDigestConflict();
            trusted=requiredDigest??trusted;
            await Save(plan,destination,token,status,verificationProxy,artifactProxy,trusted,overwrite,useMirror,Transfer).ConfigureAwait(false);
        }

        internal delegate Task Receive(Uri url,string file,string expected,CancellationToken token,Uri proxy,bool redirects,DownloadMeter meter);

        internal static async Task Save(DownloadPlan plan,string destination,CancellationToken token,IProgress<string> status,
            Uri verificationProxy,Uri artifactProxy,string trusted,bool overwrite,bool useMirror,Receive receive)
        {
            var meter=status as DownloadMeter;
            string tmp=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)),".codexlink-"+Guid.NewGuid().ToString("N")+".part");
            try
            {
                if(useMirror) {
                    if(meter!=null) meter.Connecting(true);
                    status.Report("正在匿名直连公开镜像，完成后核验 SHA-256…");
                    try {await receive(plan.Mirror,tmp,trusted,token,artifactProxy,false,meter).ConfigureAwait(false);}
                    catch(Exception e) {
                        token.ThrowIfCancellationRequested();
                        if(!(e is WebException || e is IOException || e is CryptographicException)) throw;
                        status.Report(e is CryptographicException ? "镜像内容与官方校验值不同，正在改用原址。" : "镜像读取失败，正在改用原址。");
                        File.Delete(tmp);useMirror=false;
                    }
                }
                if(!useMirror) {
                    token.ThrowIfCancellationRequested();
                    if(meter!=null) meter.Connecting(false);
                    status.Report("正在通过专线下载原文件…");
                    await receive(plan.Origin,tmp,trusted,token,verificationProxy,true,meter).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                if(overwrite && File.Exists(destination)) File.Replace(tmp,destination,null); else File.Move(tmp,destination);
                status.Report((useMirror ? "公开镜像直连" : "专线")+"下载完成"+(trusted==null ? "。" : "，SHA-256 已核验。"));
                if(meter!=null) meter.Published();
            }
            finally {if(File.Exists(tmp)) File.Delete(tmp);}
        }

        internal static async Task Copy(Stream input,string file,long length,string expected,CancellationTokenSource idle,
            CancellationToken token,DownloadMeter meter)
        {
            using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            using(var sha=SHA256.Create())
            {
                if(meter!=null) meter.Start(length);
                var buffer=new byte[65536]; long total=0; int n;
                while((n=await input.ReadAsync(buffer,0,buffer.Length,idle.Token).ConfigureAwait(false))>0)
                {
                    token.ThrowIfCancellationRequested();
                    await output.WriteAsync(buffer,0,n,token).ConfigureAwait(false);
                    sha.TransformBlock(buffer,0,n,buffer,0);total+=n;
                    if(meter!=null) meter.Advance(total);
                    idle.CancelAfter(30000);
                }
                token.ThrowIfCancellationRequested();
                if(meter!=null) meter.Verify();
                if(length>=0 && total!=length) throw new IOException("文件传输提前结束。");
                sha.TransformFinalBlock(new byte[0],0,0);
                string actual=BitConverter.ToString(sha.Hash).Replace("-","").ToLowerInvariant();
                if(expected!=null && !String.Equals(expected,actual,StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("下载内容未通过 SHA-256 核验。");
                if(meter!=null) meter.Saving(actual,expected!=null);
            }
        }

        static async Task Transfer(Uri url,string file,string expected,CancellationToken token,Uri proxy,bool redirects,DownloadMeter meter)
        {
            // Follow only HTTPS redirects; this downloader has no cookies or ambient authentication.
            for(int hops=0;hops<6;hops++) {
                token.ThrowIfCancellationRequested();
                var request=Request(url,"GET");
                request.Proxy=new WebProxy(proxy,false);
                using(var idle=CancellationTokenSource.CreateLinkedTokenSource(token))
                using(idle.Token.Register(request.Abort))
                {
                    idle.CancelAfter(30000);
                    using(var response=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    {
                        int code=(int)response.StatusCode;
                        if(code>=300 && code<400)
                        {
                            if(!redirects) throw new IOException("镜像要求跳转，已切回专线。");
                            Uri next;
                            if(!Uri.TryCreate(url,response.Headers["Location"],out next) || !DownloadPlan.PublicHost(next))
                                throw new IOException("下载重定向无效。");
                            url=next;continue;
                        }
                        if(code!=200) throw new IOException("下载源返回 HTTP "+code+"。");
                        using(var input=response.GetResponseStream())
                            await Copy(input,file,response.ContentLength,expected,idle,token,meter).ConfigureAwait(false);
                        return;
                    }
                }
            }
            throw new IOException("下载重定向次数过多。");
        }
    }
}
