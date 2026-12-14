using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace CodexLink
{
    internal static class StaticExit
    {
        internal static async Task Verify(Uri relay,Settings settings,string root,CancellationToken token)
        {
            IPAddress expected;int port;string label;
            bool supplier=NodeSync.TryBoundIdentity(settings,out expected,out port,out label);
            string pin=Path.Combine(root,"static-us-exit.txt");
            IPAddress saved=null;
            if(File.Exists(pin) && (new FileInfo(pin).Length>100 || !IPAddress.TryParse(File.ReadAllText(pin).Trim(),out saved) ||
                saved.AddressFamily!=AddressFamily.InterNetwork || !DownloadRouting.Public(saved)))
                throw new IOException("保存的静态出口无法读取，请核对节点配置。");
            if(supplier && saved!=null && !saved.Equals(expected))
                throw new IOException("当前节点与已绑定的静态出口不同，请核对原节点。");
            expected=supplier?expected:saved;
            if(expected==null || expected.AddressFamily!=AddressFamily.InterNetwork || !DownloadRouting.Public(expected))
                throw new IOException("请导入带有指定公网 IP 的美国静态节点，再开启全局 TUN。");
            IPAddress actual=await Witness(relay,false,token).ConfigureAwait(false) ?? await Witness(relay,true,token).ConfigureAwait(false);
            if(actual==null || !expected.Equals(actual))
                throw new IOException("未能核实约定的美国静态出口，公网流量已暂停。");
            if(saved==null){
                string value=actual.ToString();
                if(File.Exists(pin) && String.Equals(File.ReadAllText(pin).Trim(),value,StringComparison.Ordinal)) return;
                string temp=pin+"."+Guid.NewGuid().ToString("N")+".tmp";
                try {File.WriteAllText(temp,value);if(File.Exists(pin)) File.Replace(temp,pin,null);else File.Move(temp,pin);}
                finally {if(File.Exists(temp)) File.Delete(temp);}
            }
        }
        static async Task<IPAddress> Witness(Uri relay,bool fallback,CancellationToken token)
        {
            var url=fallback?"https://api.ip.sb/geoip":"https://www.cloudflare.com/cdn-cgi/trace";
            var request=(HttpWebRequest)WebRequest.Create(url);
            request.Proxy=new WebProxy(relay,false);request.AllowAutoRedirect=false;request.KeepAlive=false;
            request.UserAgent="CodexLink Network Check";request.MaximumResponseHeadersLength=16;
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(deadline.Token.Register(request.Abort)){
                deadline.CancelAfter(12000);
                try {
                    using(var response=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    using(var reader=new StreamReader(response.GetResponseStream(),Encoding.UTF8)){
                        if(response.StatusCode!=HttpStatusCode.OK || response.ContentLength>8192)return null;
                        var data=new char[8193];int size=0,n;
                        while(size<data.Length && (n=await reader.ReadAsync(data,size,data.Length-size).ConfigureAwait(false))>0) size+=n;
                        if(size==data.Length)return null;
                        var fields=new Dictionary<string,object>(StringComparer.Ordinal);
                        string body=new string(data,0,size);
                        if(fallback) fields=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(body);
                        else foreach(string row in body.Split('\n')){
                            int eq=row.IndexOf('=');if(eq>0)fields[row.Substring(0,eq)]=row.Substring(eq+1).Trim();
                        }
                        object country,address;IPAddress ip;
                        if(fields==null || !fields.TryGetValue(fallback?"country_code":"loc",out country) || !(country is string) ||
                            !fields.TryGetValue("ip",out address) || !IPAddress.TryParse(address as string,out ip)) return null;
                        if((string)country!="US") throw new System.Security.SecurityException("出口服务报告了美国以外的地区，公网流量已暂停。");
                        return ip.AddressFamily==AddressFamily.InterNetwork && DownloadRouting.Public(ip) ? ip:null;
                    }
                } catch(WebException e){if(e.Response!=null)e.Response.Dispose();token.ThrowIfCancellationRequested();}
                  catch(IOException){token.ThrowIfCancellationRequested();} catch(ArgumentException){} catch(InvalidOperationException){token.ThrowIfCancellationRequested();}
                return null;
            }
        }
    }
}
