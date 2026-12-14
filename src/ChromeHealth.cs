using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class ChromeHealth
    {
        private sealed class Target
        {
            internal readonly Uri Address;
            private readonly int expectedStatus;

            internal Target(string address,int status)
            {
                Address=new Uri(address);
                expectedStatus=status;
            }

            internal bool Accepts(RouteResult result)
            {
                return result.Stage=="service" && result.StatusCode==expectedStatus;
            }
        }

        private static readonly Target Google=new Target("https://connectivitycheck.gstatic.com/generate_204",204);
        private static readonly Target Cloudflare=new Target("https://www.cloudflare.com/cdn-cgi/trace",200);
        private Target preferred=Google;
        internal const int ProbeBudgetMs = 4000;
        const int BackupDelayMs = 1000;

        static readonly Dictionary<string,string> Messages = new Dictionary<string,string>(StringComparer.Ordinal) {
            {"chrome_timeout","Chrome 专线检测超时。"},
            {"chrome_probe","Chrome 专线的两处 HTTPS 检测均未通过。"},
            {"chrome_http","Chrome 专线的检测服务返回了异常响应。"},
            {"local","Chrome 本机转发连接失败。"},
            {"tunnel","Chrome 代理隧道连接失败。"},
            {"tls","Chrome 专线的 TLS 校验失败。"},
            {"chrome_listener","Chrome 专线监听已停止。"},
            {"core","Chrome 专线内核已停止。"},
            {"chrome_policy","Chrome 账号保护策略已失效。"},
            {"chrome_browser","受管 Chrome 进程已退出。"},
            {"chrome_guard","Chrome 账号看护已停止。"}
        };

        internal static IOException Failure(string stage)
        {
            return new IOException(Messages[stage]);
        }

        internal static string StageFor(string message,string fallback)
        {
            foreach(var pair in Messages)
                if(String.Equals(pair.Value,message,StringComparison.Ordinal)) return pair.Key;
            return fallback;
        }

        internal Task<string> CheckAsync(Uri endpoint,CancellationToken token,int budgetMs=ProbeBudgetMs)
        {
            return CheckAsync((target,stop)=>Route.ProbeChromeAsync(endpoint,target,stop,budgetMs),BackupDelayMs,budgetMs,token);
        }

        // Start the next round with the last verified target. Both sites share a deadline.
        internal async Task<string> CheckAsync(Func<Uri,CancellationToken,Task<RouteResult>> probe,
            int backupDelayMs,int budgetMs,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var primaryTarget=preferred;
            var alternateTarget=primaryTarget==Google ? Cloudflare : Google;
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(budgetMs);
                try
                {
                    var primary=probe(primaryTarget.Address,deadline.Token);
                    var launchBackup=Task.Delay(backupDelayMs,deadline.Token);
                    if(await Task.WhenAny(primary,launchBackup).ConfigureAwait(false)==primary &&
                        !deadline.IsCancellationRequested && primaryTarget.Accepts(await primary.ConfigureAwait(false))) return null;
                    if(deadline.IsCancellationRequested) return TimedOut(token);

                    var alternate=probe(alternateTarget.Address,deadline.Token);
                    var expired=Task.Delay(Timeout.Infinite,deadline.Token);
                    var first=await Task.WhenAny(primary,alternate,expired).ConfigureAwait(false);
                    if(first==expired || deadline.IsCancellationRequested) return TimedOut(token);
                    bool primaryFirst=first==primary;
                    var firstTarget=primaryFirst ? primaryTarget : alternateTarget;
                    var firstResult=await (primaryFirst ? primary : alternate).ConfigureAwait(false);
                    if(firstTarget.Accepts(firstResult))
                    {
                        preferred=firstTarget;
                        return null;
                    }

                    var other=primaryFirst ? alternate : primary;
                    if(await Task.WhenAny(other,expired).ConfigureAwait(false)==expired || deadline.IsCancellationRequested)
                        return TimedOut(token);
                    var otherTarget=primaryFirst ? alternateTarget : primaryTarget;
                    var otherResult=await other.ConfigureAwait(false);
                    if(otherTarget.Accepts(otherResult))
                    {
                        preferred=otherTarget;
                        return null;
                    }
                    string stage=Stage(firstResult);
                    return stage==Stage(otherResult)?stage:"chrome_probe";
                }
                finally { deadline.Cancel(); }
            }
        }

        static string TimedOut(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return "chrome_timeout";
        }

        static string Stage(RouteResult result)
        {
            if(result.TimedOut || result.Stage=="cancelled") return "chrome_timeout";
            switch(result.Stage)
            {
                case "local": case "tunnel": case "tls": return result.Stage;
                case "service": return "chrome_http";
                default: return "chrome_probe";
            }
        }

        // Keep checking ownership and the listening socket even while HTTPS is pending.
        internal static async Task WatchAsync(Func<bool> requested,Func<string> localFault,Func<long> clientFailures,
            Func<CancellationToken,Task<string>> probe,CancellationToken token,int tickMs=200,int intervalMs=5000,
            Action<bool> suspend=null,Func<CancellationToken,Task<string>> confirm=null)
        {
            var sinceProbe=Stopwatch.StartNew();
            var sinceFailureProbe=new Stopwatch();
            Task<string> pending=null;
            long checkedFailures=0;
            bool confirming=false, paused=false;
            using(var active=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                try
                {
                    for(;;)
                    {
                        token.ThrowIfCancellationRequested();
                        if(!requested()) return;
                        string fault=localFault();
                        if(fault!=null) throw Failure(fault);

                        long failures=clientFailures();
                        bool raised=failures!=checkedFailures;
                        // Respond to the first browser failure immediately and coalesce nearby ones.
                        bool failureDue=raised && (!sinceFailureProbe.IsRunning || sinceFailureProbe.ElapsedMilliseconds>=intervalMs);
                        if(pending==null && (sinceProbe.ElapsedMilliseconds>=intervalMs || failureDue))
                        {
                            checkedFailures=failures;
                            if(raised) sinceFailureProbe.Restart();
                            pending=paused ? confirm(active.Token) : probe(active.Token);
                        }
                        if(pending!=null && pending.IsCompleted)
                        {
                            string result=await pending.ConfigureAwait(false);
                            if(result=="chrome_timeout" && confirm!=null && suspend!=null)
                            {
                                if(!confirming && !paused)
                                {
                                    // The relay is still pinned. A slow website is insufficient to cut active sockets.
                                    confirming=true;
                                    pending=confirm(active.Token);
                                    continue;
                                }
                                if(!paused) {suspend(true);paused=true;}
                            }
                            else
                            {
                                if(result!=null) throw Failure(result);
                                if(paused) {suspend(false);paused=false;}
                            }
                            confirming=false;
                            pending=null;
                            sinceProbe.Restart();
                        }
                        await Task.Delay(tickMs,token).ConfigureAwait(false);
                    }
                }
                finally { active.Cancel(); }
            }
        }
    }

    internal sealed class ChromeReconnect
    {
        static readonly int[] RetrySeconds = {3,6,12,24,48,60};
        readonly Func<int> jitter;
        internal ChromeReconnect(Func<int> jitter=null) {var random=new Random();this.jitter=jitter??(()=>random.Next(0,751));}
        DateTime lastReady;
        DateTime next;
        int failures;

        internal bool Due(DateTime now,bool requested) { return requested && now>=next; }

        internal void Restart()
        {
            failures=0;
            lastReady=next=DateTime.MinValue;
        }

        internal void Ready(DateTime now) { lastReady=now; }

        internal void Failed(DateTime now)
        {
            if(lastReady!=DateTime.MinValue && now>=lastReady.AddSeconds(45)) failures=0;
            lastReady=DateTime.MinValue;
            next=now.AddMilliseconds(Math.Min(60000,1000*RetrySeconds[failures]+jitter()));
            failures=Math.Min(failures+1,RetrySeconds.Length-1);
        }
    }
}
