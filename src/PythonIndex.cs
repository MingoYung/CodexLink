using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    // A scoped pip Simple API. PyPI remains the authority on versions, yanks and content hashes.
    // Only the public wheel URL changes. pip verifies its original PyPI hash after redirecting.
    internal sealed class PythonIndex : IDisposable
    {
        readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
        readonly CancellationTokenSource life=new CancellationTokenSource();
        readonly SemaphoreSlim slots=new SemaphoreSlim(8);
        readonly Uri verificationProxy,artifactProxy;
        readonly Func<bool> allowMirror;
        readonly string cache;
        readonly string prefix="/"+Guid.NewGuid().ToString("N")+"/";
        readonly Action<string> observe;
        const int MaxIndex=512*1024;
        internal readonly string IndexUrl;

        internal PythonIndex(Uri verificationProxy,Action<string> observe=null,Uri artifactProxy=null,string cache=null,Func<bool> allowMirror=null)
        {
            this.verificationProxy=verificationProxy;this.observe=observe;this.artifactProxy=artifactProxy;this.cache=cache;
            this.allowMirror=allowMirror;
            listener.Server.ExclusiveAddressUse=true;listener.Start(16);
            IndexUrl="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port+prefix+"simple/";
            Task.Run((Func<Task>)Accept);
        }
        internal void Configure(Dictionary<string,string> env)
        {
            foreach(string key in new[]{"PIP_INDEX_URL","PIP_EXTRA_INDEX_URL","PIP_CONFIG_FILE","PIP_NO_INDEX","PIP_FIND_LINKS"})
                if(!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))) return;
            var roots=new[]{Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)};
            if(roots.Any(root=>File.Exists(Path.Combine(root,"pip","pip.ini")))) return;
            var venv=Environment.GetEnvironmentVariable("VIRTUAL_ENV");
            if(!String.IsNullOrEmpty(venv) && File.Exists(Path.Combine(venv,"pip.ini"))) return;
            env["PIP_INDEX_URL"]=IndexUrl;
        }
        async Task Accept()
        {
            try {while(!life.IsCancellationRequested){
                var peer=await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                if(!slots.Wait(0)){peer.Close();continue;}
                Serve(peer);
            }} catch(ObjectDisposedException){} catch(SocketException){if(!life.IsCancellationRequested)throw;}
        }
        async void Serve(TcpClient peer)
        {
            using(peer) using(var bounded=CancellationTokenSource.CreateLinkedTokenSource(life.Token))
            using(bounded.Token.Register(peer.Close))
            try {
                bounded.CancelAfter(4000);
                var stream=peer.GetStream();var header=new byte[12288];int used=0;
                string request=null;
                while(used<header.Length){
                    int n=await stream.ReadAsync(header,used,header.Length-used,bounded.Token).ConfigureAwait(false);
                    if(n==0) return;
                    used+=n;request=Encoding.ASCII.GetString(header,0,used);
                    if(request.Contains("\r\n\r\n")) break;
                }
                if(request==null || !request.Contains("\r\n\r\n")) return;
                var line=request.Substring(0,request.IndexOf("\r\n",StringComparison.Ordinal)).Split(' ');
                if(line.Length!=3 || (line[0]!="HEAD" && line[0]!="GET") || !line[1].StartsWith(prefix,StringComparison.Ordinal)) {
                    await Reply(stream,404,null,null,true);return;
                }
                bounded.CancelAfter(13000);
                string path=line[1].Substring(prefix.Length);
                var project=Regex.Match(path,@"\Asimple/([a-z0-9][a-z0-9.-]{0,190})/?\z");
                if(project.Success){
                    var official=new Uri("https://pypi.org/simple/"+project.Groups[1].Value+"/");
                    string json=null;
                    if(request.IndexOf("application/vnd.pypi.simple.v1+json",StringComparison.OrdinalIgnoreCase)>=0)
                        json=await Project(official,bounded.Token).ConfigureAwait(false);
                    if(json==null){await Reply(stream,302,null,official,true);return;}
                    await Reply(stream,200,Encoding.UTF8.GetBytes(json),null,line[0]=="HEAD");return;
                }
                var wheel=Regex.Match(path,@"\Afile/([a-fA-F0-9]{64})(/packages/[A-Za-z0-9./_+-]+\.whl)\z");
                if(wheel.Success){
                    var plan=DownloadPlan.Parse("https://files.pythonhosted.org"+wheel.Groups[2].Value);
                    if(plan.Mirror!=null){
                        if(line[0]=="HEAD" || (allowMirror!=null && !allowMirror()) || artifactProxy==null || cache==null || verificationProxy==null ||
                            await DirectDownload.SizeThroughLine(plan.Origin,verificationProxy,bounded.Token).ConfigureAwait(false)<DirectDownload.LargeFile){
                            if(observe!=null) observe("pip origin through static line");
                            await Reply(stream,302,null,plan.Origin,true);return;
                        }
                        bounded.CancelAfter(Timeout.Infinite);
                        var file=Path.Combine(Directory.CreateDirectory(cache).FullName,Guid.NewGuid().ToString("N")+".whl");
                        try {
                            await DirectDownload.Fetch(plan,file,bounded.Token,new Progress<string>(s=>{if(observe!=null)observe(s);}),
                                verificationProxy,artifactProxy,wheel.Groups[1].Value).ConfigureAwait(false);
                            using(var contents=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true)){
                                var headers=Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/octet-stream\r\nContent-Length: "+contents.Length+"\r\n\r\n");
                                await stream.WriteAsync(headers,0,headers.Length,bounded.Token).ConfigureAwait(false);
                                await contents.CopyToAsync(stream,65536,bounded.Token).ConfigureAwait(false);
                            }
                        } finally {if(File.Exists(file)) File.Delete(file);}
                        return;
                    }
                }
                await Reply(stream,404,null,null,true);
            } catch(Exception){ /* client cancellation, malformed local input, or shutdown closes this one request */ }
            finally {slots.Release();}
        }
        async Task<string> Project(Uri official,CancellationToken stop)
        {
            if(verificationProxy==null) return null;
            string body=await Metadata(official,verificationProxy,9000,stop).ConfigureAwait(false);
            if(body==null) return null;
            var json=new JavaScriptSerializer {MaxJsonLength=MaxIndex*4};
            try {
                var index=json.Deserialize<Dictionary<string,object>>(body);
                object files;
                if(index==null || !index.TryGetValue("files",out files) || !(files is IList)) return null;
                var url=new Uri(IndexUrl);
                foreach(var item in (IList)files) {
                    var row=item as Dictionary<string,object>;object link,digests,hash;
                    if(row==null || !row.TryGetValue("url",out link) || !(link is string) ||
                        !row.TryGetValue("hashes",out digests) || !(digests is Dictionary<string,object>) ||
                        !((Dictionary<string,object>)digests).TryGetValue("sha256",out hash) || !(hash is string) ||
                        !Regex.IsMatch((string)hash,@"\A[a-fA-F0-9]{64}\z")) continue;
                    Uri origin;
                    if(!Uri.TryCreate(official,(string)link,out origin) || origin.Scheme!="https" ||
                        origin.Host!="files.pythonhosted.org" || !origin.AbsolutePath.EndsWith(".whl",StringComparison.Ordinal)) continue;
                    var plan=DownloadPlan.Parse(origin.AbsoluteUri);
                    if(plan.Mirror==null) continue;
                    row["url"]=new Uri(url,"../file/"+(string)hash+origin.AbsolutePath).AbsoluteUri;
                    row.Remove("core-metadata");row.Remove("dist-info-metadata");
                }
                if(observe!=null) observe("pip index from official PyPI");
                return json.Serialize(index);
            } catch(ArgumentException){return null;} catch(InvalidOperationException){return null;}
        }
        static async Task<string> Metadata(Uri url,Uri proxy,int budget,CancellationToken stop)
        {
            using(var bounded=CancellationTokenSource.CreateLinkedTokenSource(stop)){
                bounded.CancelAfter(budget);
                var request=(HttpWebRequest)WebRequest.Create(url);
                request.Proxy=proxy==null?null:new WebProxy(proxy,false);request.AllowAutoRedirect=false;
                request.Accept="application/vnd.pypi.simple.v1+json";request.KeepAlive=false;
                request.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
                using(bounded.Token.Register(request.Abort)) try {
                    using(var reply=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    using(var reader=new StreamReader(reply.GetResponseStream(),Encoding.UTF8)){
                        if(reply.StatusCode!=HttpStatusCode.OK || reply.ContentLength>MaxIndex) return null;
                        var chars=new char[MaxIndex+1];int used=0,n;
                        while(used<chars.Length && (n=await reader.ReadAsync(chars,used,chars.Length-used).ConfigureAwait(false))>0)used+=n;
                        return used<=MaxIndex?new string(chars,0,used):null;
                    }
                }catch(WebException e){if(e.Response!=null)e.Response.Dispose();stop.ThrowIfCancellationRequested();return null;}
                catch(IOException){stop.ThrowIfCancellationRequested();return null;}
            }
        }
        static async Task Reply(Stream stream,int status,byte[] payload,Uri location,bool head)
        {
            string headers="HTTP/1.1 "+(status==200?"200 OK":status==302?"302 Found":"404 Not Found")+"\r\nConnection: close\r\nCache-Control: no-store\r\n";
            if(location!=null) headers+="Location: "+location.AbsoluteUri+"\r\n";
            if(payload!=null) headers+="Content-Type: application/vnd.pypi.simple.v1+json\r\n";
            var bytes=Encoding.ASCII.GetBytes(headers+"Content-Length: "+(payload==null?0:payload.Length)+"\r\n\r\n");
            await stream.WriteAsync(bytes,0,bytes.Length).ConfigureAwait(false);
            if(!head && payload!=null) await stream.WriteAsync(payload,0,payload.Length).ConfigureAwait(false);
        }
        public void Dispose(){life.Cancel();listener.Stop();}
    }
}
