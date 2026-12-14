using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class EdgePages : IDisposable
    {
        static readonly Lazy<string> startBody=new Lazy<string>(LoadStartPage);
        readonly WebProxy proxy;
        readonly string group="EdgePublic-"+Guid.NewGuid().ToString("N");
        readonly HashSet<ServicePoint> connections=new HashSet<ServicePoint>();
        bool closed;

        internal EdgePages(Uri ingress)
        {
            if(ingress!=null) proxy=new WebProxy(ingress,false);
        }

        static string LoadStartPage()
        {
            var assembly=typeof(EdgePages).Assembly;
            using(var source=assembly.GetManifestResourceStream("EdgeStart.html"))
            using(var reader=new StreamReader(source,System.Text.Encoding.UTF8))
            using(var icon=assembly.GetManifestResourceStream("CodexLink.ico"))
            using(var png=new MemoryStream())
            {
                var frames=new System.Windows.Media.Imaging.IconBitmapDecoder(icon,
                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames;
                var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Linq.Enumerable.FirstOrDefault(frames,f=>f.PixelWidth==96)??frames[0]);
                encoder.Save(png);
                string html=reader.ReadToEnd().Replace("{{mark}}",Convert.ToBase64String(png.ToArray()));
                return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(html));
            }
        }

        internal static object StartResponse(string id)
        {
            return new {requestId=id,responseCode=200,body=startBody.Value,responseHeaders=new[]{
                new{name="Content-Type",value="text/html; charset=utf-8"},
                new{name="Cache-Control",value="no-store"},
                new{name="Referrer-Policy",value="no-referrer"},
                new{name="X-DNS-Prefetch-Control",value="off"},
                new{name="Content-Security-Policy",value="default-src 'none'; img-src data:; style-src 'unsafe-inline'; "+
                    "script-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'"}
            }};
        }

        public void Dispose()
        {
            lock(connections)
            {
                closed=true;
                foreach(var point in connections) point.CloseConnectionGroup(group);
                connections.Clear();
            }
        }

        internal const string Mirror="mirrors.tuna.tsinghua.edu.cn";
        internal static readonly string[] Hosts={"www.baidu.com","cn.bing.com",Mirror};
        internal static bool PublicPage(Uri url)
        {
            if(url==null || !url.IsAbsoluteUri || url.Scheme!="https" || !url.IsDefaultPort ||
                url.UserInfo.Length!=0 || url.Fragment.Length!=0) return false;
            string path=url.AbsolutePath;
            if(url.Host==Mirror)
                return url.Query.Length==0 && (path=="/" || Regex.IsMatch(path,@"\A/(?:rustup|pypi|ubuntu-releases|help)/(?:[a-zA-Z0-9][a-zA-Z0-9._+-]*/)*\z"));
            bool baidu=url.Host=="www.baidu.com";
            if(!baidu && url.Host!="cn.bing.com")return false;
            if(path=="/" && url.Query.Length==0)return true;
            string key=baidu?"?wd=":"?q=";
            return path==(baidu?"/s":"/search") && url.Query.StartsWith(key,StringComparison.Ordinal) &&
                url.Query.Length>key.Length && url.Query.Length<=1500 && url.Query.IndexOfAny(new[]{'&',';'})<0;
        }
        internal static DownloadPlan MirrorFile(Uri url)
        {
            if(url==null || url.Scheme!="https" || url.Host!=Mirror || !url.IsDefaultPort || url.UserInfo!="" || url.Query!="" || url.Fragment!="") return null;
            string origin=null,path=url.AbsolutePath;
            if(path.StartsWith("/rustup/dist/",StringComparison.Ordinal)) origin="https://static.rust-lang.org"+path.Substring(7);
            if(path.StartsWith("/ubuntu-releases/",StringComparison.Ordinal)) origin="https://releases.ubuntu.com"+path.Substring(16);
            if(path.StartsWith("/pypi/web/packages/",StringComparison.Ordinal)) origin="https://files.pythonhosted.org"+path.Substring(9);
            if(origin==null) return null;
            try {var plan=DownloadPlan.Parse(origin);return plan.Mirror==url?plan:null;}
            catch(ArgumentException){return null;}
        }
        internal static bool Anonymous(Dictionary<string,object> request)
        {
            if(request==null || BrowserPipe.Text(request,"method")!="GET" || request.ContainsKey("postData") ||
                Object.Equals(request.ContainsKey("hasPostData")?request["hasPostData"]:null,true) ||
                !String.IsNullOrEmpty(BrowserPipe.Text(request,"urlFragment"))) return false;
            var headers=BrowserPipe.Object(request,"headers");
            if(headers==null) return false;
            foreach(var pair in headers)
            {
                switch(pair.Key.ToLowerInvariant())
                {
                    case "authorization": case "proxy-authorization": case "cookie": case "origin": case "range": return false;
                    case "referer":
                        Uri source;
                        if(!Uri.TryCreate(pair.Value as string,UriKind.Absolute,out source) || !PublicPage(source)) return false;
                        break;
                }
            }
            return true;
        }

        internal sealed class Page
        {
            internal string Body;
            internal List<object> Headers;
        }
        internal async Task<Page> Read(Uri url,CancellationToken token)
        {
            if(proxy==null || !PublicPage(url) || token.IsCancellationRequested)return null;
            var req=(HttpWebRequest)WebRequest.Create(url);
            req.Proxy=proxy;req.AllowAutoRedirect=false;
            req.UseDefaultCredentials=false;req.PreAuthenticate=false;req.CookieContainer=null;
            // Only anonymous, verified requests in the same private window share TLS connections.
            req.KeepAlive=true;
            req.ConnectionGroupName=group;
            lock(connections)
            {
                if(closed)return null;
                connections.Add(req.ServicePoint);
            }
            req.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
            req.Method="GET";req.Accept="text/html,application/xhtml+xml";req.UserAgent="CodexLink/2.1";
            using(var time=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(time.Token.Register(req.Abort))
            {
                // A stalled public listener should give the browser its normal protected route promptly.
                time.CancelAfter(3500);
                try
                {
                    using(var res=(HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                    {
                        time.CancelAfter(3000);
                        const int maximum=2*1024*1024;
                        string mime=(res.ContentType??"").Split(';')[0].Trim();
                        if(res.StatusCode!=HttpStatusCode.OK || !String.Equals(mime,"text/html",StringComparison.OrdinalIgnoreCase) ||
                            res.Headers["Content-Disposition"]!=null || res.ContentLength>maximum)return null;
                        using(var stream=res.GetResponseStream())
                        using(var body=new MemoryStream())
                        {
                            var chunk=new byte[16384];int count;
                            while((count=await stream.ReadAsync(chunk,0,chunk.Length,time.Token).ConfigureAwait(false))>0)
                            {
                                if(body.Length+count>maximum) return null;
                                body.Write(chunk,0,count);
                            }
                            var headers=new List<object>{new{name="Content-Type",value=res.ContentType},new{name="Cache-Control",value="no-store"},
                                new{name="Referrer-Policy",value="no-referrer"}};
                            foreach(string name in new[]{"Content-Security-Policy","Content-Security-Policy-Report-Only","X-Frame-Options","X-Content-Type-Options",
                                "Permissions-Policy","Cross-Origin-Opener-Policy","Cross-Origin-Embedder-Policy","Cross-Origin-Resource-Policy","Content-Language"})
                            {
                                var values=res.Headers.GetValues(name);
                                if(values!=null)foreach(string value in values) headers.Add(new{name=name,value=value});
                            }
                            return new Page{Body=Convert.ToBase64String(body.GetBuffer(),0,(int)body.Length),Headers=headers};
                        }
                    }
                }
                catch(WebException e){if(e.Response!=null)e.Response.Dispose();return null;}
                catch(IOException){return null;}catch(OperationCanceledException){return null;}
            }
        }
    }
}
