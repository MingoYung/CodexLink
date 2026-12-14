using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    // Only a public software category can leave this process. No request URL, query, IP, or executable is sent to AI.
    internal sealed class TransferWatch
    {
        readonly object gate=new object();
        readonly CancellationToken stop;
        readonly Func<object,CancellationToken,Task<string>> advise;
        readonly Dictionary<string,DateTime> lastAdvice=new Dictionary<string,DateTime>();
        readonly Dictionary<string,string> advice=new Dictionary<string,string>();
        static readonly Regex Google=new Regex(@"(?:^|\.)(?:google(?:\.[a-z]{2,3}){1,2}|googleapis\.com|gstatic\.com|googleusercontent\.com|googlevideo\.com|youtube\.com|youtu\.be|ytimg\.com|gvt[123]\.com|googletagmanager\.com|doubleclick\.net|google-analytics\.com|googleadservices\.com|antigravity\.google|gemini\.google|withgoogle\.com)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        long total;
        string lastCategory, direction;
        internal TransferWatch(CancellationToken stop,Func<object,CancellationToken,Task<string>> advise=null)
        {
            this.stop=stop;this.advise=advise??((messages,token)=>DirectDownload.Ask(messages,token));
        }
        internal static bool ProtectedHost(string host){return String.IsNullOrWhiteSpace(host)||Google.IsMatch(host.TrimEnd('.'));}
        internal static bool EligibleProcess(int pid)
        {
            try
            {
                using(var process=System.Diagnostics.Process.GetProcessById(pid))
                {
                    string path=process.MainModule.FileName.Replace('/','\\');
                    return !Regex.IsMatch(path,@"(?:^|\\)(?:Google|Antigravity)(?:\\|\.exe$)|\\(?:chrome|language_server)\.exe$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
                }
            }
            catch(System.ComponentModel.Win32Exception){return false;}catch(InvalidOperationException){return false;}catch(ArgumentException){return false;}
        }
        static string Repository(string host)
        {
            switch(host.ToLowerInvariant().TrimEnd('.'))
            {
                case "files.pythonhosted.org": return "PyPI";
                case "static.rust-lang.org": return "Rust";
                case "releases.ubuntu.com": return "Ubuntu";
                default:return null;
            }
        }
        internal void Observe(string host,bool download,long bytes)
        {
            if(stop.IsCancellationRequested || bytes<Relay.TrafficThreshold || ProtectedHost(host) || Uri.CheckHostName(host)!=UriHostNameType.Dns) return;
            string category=Repository(host);
            lock(gate)
            {
                total++;lastCategory=category;direction=download?"下载":"上传";
                if(category==null || !download) return;
                DateTime last;
                if(lastAdvice.TryGetValue(category,out last) && DateTime.UtcNow-last<TimeSpan.FromMinutes(10)) return;
                lastAdvice[category]=DateTime.UtcNow;
            }
            Guide(category);
        }
        async void Guide(string category)
        {
            try
            {
                var messages=new[]{new{role="system",content="Public software download advisory. Reply offer to suggest checking an official checksum in the downloader, or keep to stay on the dedicated connection. You cannot authorize a direct route."},
                    new{role="user",content=category+" public repository, inbound transfer at least 8 MiB. File identity and digest unknown."}};
                string result=await advise(messages,stop).ConfigureAwait(false);
                lock(gate)advice[category]=result=="offer"?"AI 建议将官方文件链接交给「直连下载」核对。":result=="keep"?"AI 建议本次继续使用专线。":"可将官方文件链接交给「直连下载」核对。";
            }
            catch(OperationCanceledException){} catch(Exception){lock(gate)advice[category]="可将官方文件链接交给「直连下载」核对。";}
        }
        internal string Summary
        {
            get {lock(gate){
                if(total==0) return "正在监测专线，尚未发现达到 8 MiB 的流。";
                string tip;
                if(direction=="上传" || lastCategory==null || !advice.TryGetValue(lastCategory,out tip))
                    tip=lastCategory!=null && direction=="下载"?"正在核对可用渠道。":"本次继续使用专线。";
                return "已检测 "+total+" 次大流量。最近"+direction+"达到 8 MiB"+(lastCategory==null?"。":"（"+lastCategory+"）。")+tip;
            }}
        }
    }
}
