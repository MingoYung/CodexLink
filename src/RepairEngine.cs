using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal sealed class RepairReport
    {
        public string Mode {get; internal set;}
        public string Config {get; internal set;}
        public string Core {get; internal set;}
        public string Stage {get; internal set;}
        public string Action {get; internal set;}
        public string Outcome {get; internal set;}
        public string Reason {get; internal set;}
        public int StatusCode {get; internal set;}
        public long ElapsedMs {get; internal set;}
        internal RouteResult Probe;
        internal int OldPort, NewPort;
        public bool Success {get; internal set;}
        public bool Changed {get; internal set;}
        public string[] AvailableActions {get; internal set;}
        public string Summary {get; internal set;}
        internal string ConfirmedRepair(bool hasActiveCore,bool occupied)
        {
            if (Success || AvailableActions == null || !AvailableActions.Contains(Action)) return "none";
            if (Action == "restart_core" && hasActiveCore) return Action;
            if (Action == "reset_core_cache" && !occupied && (Core == "corrupt" || Core == "unreadable")) return Action;
            return "none";
        }
        internal RepairReport(bool node)
        {
            Mode=node?"node":"proxy"; Config="unknown"; Core=node?"unknown":"not_needed";
            Stage="config"; Action="edit_route"; Outcome="failed"; Reason="unknown"; Summary="配置未通过检查。";
            AvailableActions=new[]{"edit_route","retest"};
        }
    }

    internal static class RepairEngine
    {
        public static Task<RepairReport> DiagnoseAsync(Settings settings,string root,CancellationToken token,PreparedLine activeLine=null,Relay activeRelay=null)
        {
            return Execute("diagnose",settings,root,activeLine,activeRelay,token,Route.ProbeAsync);
        }
        public static Task<RepairReport> ApplyAsync(string action,Settings settings,string root,PreparedLine activeLine,Relay activeRelay,CancellationToken token,
            Func<Uri,CancellationToken,Task> verifyExit=null,bool confirmedOnly=false)
        {
            if(action!="retest" && action!="restart_core" && action!="reset_core_cache")
                throw new ArgumentException("该操作需要在对应界面完成。");
            return Execute(action,settings,root,activeLine,activeRelay,token,Route.ProbeAsync,verifyExit,confirmedOnly);
        }
#if REPAIR_TESTS
        internal static Task<RepairReport> Fixture(string action,Settings settings,string root,PreparedLine line,Relay relay,
            CancellationToken token,Func<Uri,CancellationToken,Task<RouteResult>> probe,Func<Uri,CancellationToken,Task> verifyExit=null,bool confirmedOnly=false)
        {return Execute(action,settings,root,line,relay,token,probe,verifyExit,confirmedOnly);}
#endif
        private static async Task<RepairReport> Execute(string action,Settings settings,string root,PreparedLine line,Relay activeRelay,
            CancellationToken token,Func<Uri,CancellationToken,Task<RouteResult>> probe,Func<Uri,CancellationToken,Task> verifyExit=null,bool confirmedOnly=false)
        {
            var clock=Stopwatch.StartNew();
            bool node=settings!=null && !String.IsNullOrEmpty(settings.NodeJson);
            ClashCore original=line==null?null:line.Core;
            bool swapped=false;
            var r=new RepairReport(node);
            try
            {
                token.ThrowIfCancellationRequested();
                await Task.Run(delegate
                {
                    if(settings==null) throw new InvalidDataException();
                    // A prior UI load may have presented defaults after a DPAPI
                    // or XML failure. Report that failure until a valid save.
                    if(File.Exists(Path.Combine(root,"settings.xml"))) Settings.Read(root);
                    if(node) NodeImport.Validate(settings.NodeJson); else Upstream.Parse(settings.Address);
                    r.Config="valid";
                    if(node) {r.Stage="core"; r.Core=ClashCore.InspectImage(root);}
                },token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                bool restart=action=="restart_core",reset=action=="reset_core_cache";
                if((restart || reset) && !node)
                {
                    r.Outcome="blocked"; r.Summary="当前使用代理地址，没有受管节点内核。"; r.Action="retest"; return r;
                }
                if(reset)
                {
                    if(line!=null || activeRelay!=null)
                    {
                        r.Outcome="blocked"; r.Action="none";
                        r.Summary="会话正在使用线路。关闭专用会话后可以恢复内核缓存。"; return r;
                    }
                    if(confirmedOnly && r.Core=="verified")
                    {
                        r.Success=true;r.Action="none";r.Outcome="skipped";r.Summary="内核文件已经通过校验。";return r;
                    }
                    await Task.Run(()=>ClashCore.RestoreImage(root),token).ConfigureAwait(false);
                    r.Core=ClashCore.InspectImage(root);
                    r.Success=r.Core=="verified"; r.Changed=r.Success; r.Outcome=r.Success?"restored":"failed";
                    r.Action=r.Success?"retest":"reset_core_cache";
                    r.Summary=r.Success?"已从内置资源恢复内核，SHA-256 校验通过。":"内核文件校验失败。"; return r;
                }
                if(r.Core=="corrupt" || r.Core=="unreadable")
                {
                    r.Action="reset_core_cache"; r.Summary=r.Core=="corrupt"?"内核文件与发布版本的 SHA-256 不一致。":"无法读取受管内核文件。";
                    if(line!=null || activeRelay!=null) {r.Action="none";r.Summary+=" 先关闭专用会话，再恢复内核缓存。";}
                    return r;
                }
                ClashCore candidate=null;
                try
                {
                    string before=r.Core;
                    Upstream endpoint;
                    if(node)
                    {
                        candidate=await Task.Run(()=>ClashCore.Start(NodeImport.Validate(settings.NodeJson).Json,root),token).ConfigureAwait(false);
                        r.Core=before=="missing"?"restored":"verified"; endpoint=candidate.Endpoint;
                    }
                    else endpoint=Upstream.Parse(settings.Address);
                    token.ThrowIfCancellationRequested();
                    r.Stage="local";
                    int pid;
                    using(var self=Process.GetCurrentProcess()) pid=self.Id;
                    using(var diagnostic=new Relay(endpoint,id=>id==pid))
                    {
                        var result=await probe(diagnostic.Endpoint,token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        r.Probe=result; r.Stage=result.Stage; r.StatusCode=result.StatusCode; r.Success=result.Success;
                        if(restart && line!=null && r.Success && verifyExit!=null)
                        {
                            r.Stage="exit";
                            await verifyExit(diagnostic.Endpoint,token).ConfigureAwait(false);
                            r.Stage=result.Stage;
                        }
                        if(!r.Success)
                        {
                            string reason;int upstreamHttp;
                            diagnostic.FailureSnapshot(out reason,out upstreamHttp);
                            r.Reason=result.TimedOut?"timeout":reason;
                            if(result.Stage=="tunnel" && upstreamHttp!=0) r.StatusCode=upstreamHttp;
                        }
                    }
                    r.Outcome=r.Success?"passed":"failed"; r.Summary=ProbeSummary(r);
                    r.Action=Recommendation(r);
                    if(restart && !r.Success)
                    {
                        if(line!=null) {r.Outcome="rollback";r.Summary+=" 候选内核未采用，当前会话保持原线路。";}
                        return r;
                    }
                    if(restart && line!=null)
                    {
                        token.ThrowIfCancellationRequested();
                        if(confirmedOnly && original!=null && original==line.Core && original.IsRunning && activeRelay!=null)
                        {
                            if(activeRelay.HasVerifiedConnection)
                            {
                                r.Success=true;r.Outcome="skipped";r.Action="none";r.Summary="当前线路已重新建立隧道。";return r;
                            }
                            var lastCheck=await ProbeActiveCore(line,pid,token,probe).ConfigureAwait(false);
                            if(lastCheck.Success || (lastCheck.Stage=="service" && lastCheck.StatusCode!=0))
                            {
                                r.Probe=lastCheck;r.Success=lastCheck.Success;r.Stage=lastCheck.Stage;r.StatusCode=lastCheck.StatusCode;
                                r.Outcome=r.Success?"skipped":"failed";r.Action=r.Success?"none":Recommendation(r);
                                r.Summary=r.Success?"当前线路复测通过。":ProbeSummary(r);return r;
                            }
                        }
                        if(activeRelay==null || !line.TryReplaceCore(activeRelay,original,candidate))
                        {
                            r.Success=false;r.Outcome="blocked";r.Action="retest";
                            r.Summary="线路已变化、正在关闭，或上一内核仍在收尾。本次未切换。";return r;
                        }
                        candidate=null; swapped=true;r.Changed=true;
                        var check=await ProbeActiveCore(line,pid,token,probe).ConfigureAwait(false);
                        r.Success=check.Success && line.Core!=null && line.Core.IsRunning;
                        r.Probe=check;r.Stage=check.Stage; r.StatusCode=check.StatusCode;
                        r.Outcome=r.Success?"swapped":"failed"; r.Action=r.Success?"none":"retest";
                        r.Summary=r.Success?"新内核已接入，线路复测通过。原有隧道可自然结束。":"新内核已接入，切换后的线路复测未通过。";
                        return r;
                    }
                    if(restart)
                    {
                        r.Outcome="tested";r.Summary="已启动独立内核并验证到服务的连接，测试内核已收尾。";return r;
                    }
                    if(node && line!=null && line.Core!=null && r.Success &&
                        (!line.Core.IsRunning || (activeRelay!=null && activeRelay.HasUnrecoveredFailure)))
                    {
                        if(line.Core.IsRunning)
                        {
                            var check=await ProbeActiveCore(line,pid,token,probe).ConfigureAwait(false);
                            r.Probe=check;r.Stage=check.Stage; r.StatusCode=check.StatusCode; r.Success=check.Success;
                            if(check.Success || (check.Stage=="service" && check.StatusCode!=0))
                            {
                                r.Outcome=check.Success?"passed":"failed";
                                r.Action=check.Success?"none":Recommendation(r);
                                r.Summary=check.Success?"当前节点复测通过，上一次隧道中断已记录。":ProbeSummary(r);
                                return r;
                            }
                        }
                        r.Success=false;r.Outcome="failed";r.Action="restart_core";
                        r.Summary=!line.Core.IsRunning?"临时线路可达服务，当前会话的节点内核已结束。可保留 Codex 并重启内核。":
                            "临时线路可达服务，当前会话的转发仍有未恢复的错误。可保留 Codex 并重启内核。";
                    }
                }
                finally {if(candidate!=null) candidate.Dispose();}
            }
            catch(OperationCanceledException) {r.Outcome="cancelled";r.Action="retest";r.Success=false;r.Summary="已取消本轮检查。";throw;}
            catch(Exception)
            {
                r.Success=false;
                if(r.Config!="valid") {r.Config="invalid";r.Stage="config";r.Action="edit_route";r.Summary="保存的配置无法解析或解密，请在连接设置中重新保存。";}
                else if(r.Stage=="exit") {r.Action="retest";r.Summary="候选节点的固定出口核验失败，原有线路继续使用。";}
                else if(swapped) {r.Action="retest";r.Summary="新内核已接入，切换后的线路复测未完成。";}
                else if(r.Stage=="core")
                {
                    r.Action=action=="reset_core_cache"?"reset_core_cache":"edit_route";
                    r.Summary=action=="reset_core_cache"?"内核缓存恢复未完成，请检查助手数据目录的可写性。":"内核准备失败，请检查导入节点的参数及助手数据目录。";
                }
                else {r.Action="retest";r.Summary="本地线路检查未完成，可重试。";}
                r.Outcome=(action=="restart_core" && line!=null && !swapped)?"rollback":"failed";
            }
            finally
            {
                r.ElapsedMs=clock.ElapsedMilliseconds; r.AvailableActions=Actions(r,line!=null || activeRelay!=null);
                RepairJournal.Append(root,action,r);
            }
            return r;
        }
        private static async Task<RouteResult> ProbeActiveCore(PreparedLine line,int pid,CancellationToken token,
            Func<Uri,CancellationToken,Task<RouteResult>> probe)
        {
            using(var verification=new Relay(line.Upstream,id=>id==pid))
            {
                var result=await probe(verification.Endpoint,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return result;
            }
        }
        private static string Recommendation(RepairReport r)
        {
            if(r.Stage=="service" && (r.StatusCode==401 || r.StatusCode==403)) return "check_login";
            if(r.Success) return "none";
            return r.Stage=="tunnel"?"edit_route":"retest";
        }
        private static string ProbeSummary(RepairReport r)
        {
            if(r.Reason=="auth_required") return "上游代理拒绝认证"+(r.StatusCode==407?"（HTTP 407）":"")+"，请核对代理凭据及认证方式。";
            if(r.Reason=="refused") return "上游报告连接被拒绝，请检查代理监听端口及目标服务。";
            if(r.Reason=="timeout") return (r.Stage=="tls"?"TLS 握手":r.Stage=="service"?"等待服务响应":r.Stage=="local"?"连接本地转发":"建立代理隧道")+"超时，请检查线路后重试。";
            if(r.Stage=="service" && r.StatusCode>0)
                return "已完成连接和 TLS 检查，服务返回 HTTP " + r.StatusCode + "。" +
                    (r.StatusCode==401?"匿名检测已到达登录边界。":r.StatusCode==403?"服务拒绝了匿名探测。":"");
            if(r.Stage=="tls") return "已建立代理隧道，TLS 握手未完成。";
            if(r.Stage=="tunnel") return "本地转发已就绪，上游代理未能建立隧道。" + (r.StatusCode>0?" HTTP "+r.StatusCode+"。":"");
            return r.Stage=="service"?"已完成 TLS 握手，未收到完整服务响应。":"未能接入本地转发，建议重新检测。";
        }
        private static string[] Actions(RepairReport r,bool active)
        {
            var list=new List<string>();
            if(r.Action!="none" && !(r.Action=="reset_core_cache" && active)) list.Add(r.Action);
            list.Add("retest");
            if(r.Mode=="node" && r.Config=="valid")
            {
                if(r.Core=="verified" || r.Core=="restored" || r.Core=="missing") list.Add("restart_core");
                if(!active) list.Add("reset_core_cache");
            }
            list.Add("edit_route");
            if(r.Stage=="service" && (r.StatusCode==401 || r.StatusCode==403)) list.Add("check_login");
            list.Add("none");return list.Distinct().ToArray();
        }
        public static string History(string root,int limit) {return RepairJournal.History(root,limit);}
        public static void Record(string root,string eventId,string action,string outcome) {RepairJournal.Record(root,eventId,action,outcome);}
        public static void RecordApiError(string root,string kind) {RepairJournal.ApiError(root,kind);}
        public static void Observed(string root,string stage)
        {
            RepairJournal.Append(root,"observed",new RepairReport(false){Mode="unknown",Stage=stage,Action="none",Outcome="failed",Core="unknown"});
        }
    }

    // A fixed, bounded ledger. History readers parse and allow-list fields
    // again, so arbitrary content added to a log never enters the UI or AI.
    internal static class RepairJournal
    {
        private const int MaxBytes=65536;
        private static readonly object gate=new object();
        private static readonly Dictionary<string,int> lost=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false);
        private static readonly string[] ExternalEvents={"manual_detect","auto_detect","ai_consult","ai_repair","local_repair","repair_verify","requested","applied","skipped","settings_saved","recovered",
"port_fault","port_provider","port_login","port_submit","port_receipt","port_verify","chrome_lock","chrome_retry","chrome_ready","chrome_hold","chrome_resume"};
        private static readonly string[] ExternalResults={"success","failed","unavailable","cancelled","started","declined","rate_limited","skipped","blocked"};
        private static readonly string[] Events=new[]{"diagnose","retest","restart_core","reset_core_cache","observed","service_probe",
            "node_sync_manual","node_sync_auto"}.Concat(ExternalEvents).ToArray();
        private static readonly string[] Modes={"proxy","node"};
        private static readonly string[] Configs={"valid","invalid","unknown"};
        private static readonly string[] Cores={"not_needed","unknown","verified","missing","corrupt","unreadable","restored"};
        private static readonly string[] Stages={"config","core","local","tunnel","tls","service","model","launch","exit","cancelled","event",
            "api_http","api_dns","api_connect","api_tls","api_timeout","api_backup_proxy","api_response","api_transport","api_config","vault_locked","vault_permission","node_sync", "chrome_timeout","chrome_probe","chrome_http","chrome_listener","chrome_policy","chrome_browser","chrome_guard","chrome_start"};
        private static readonly string[] Reasons={"unknown","auth_required","refused","timeout"};
        private static readonly Dictionary<string,string> NodeSyncOutcomes=new Dictionary<string,string> {
            {"Unbound","未绑定固定出口"},{"CacheUnavailable","缓存暂不可读"},{"NodeMissing","未找到原节点"},{"Ambiguous","发现同名节点"},
            {"Invalid","候选配置无效"},{"Unchanged","节点配置一致"},{"CurrentReachable","原线路可达"},{"ProbeFailed","候选线路不通"},
            {"ExitUnknown","未能确认出口"},{"ExitChanged","出口与原固定 IP 不符"},{"Deferred","等待线路稳定"},
            {"SaveFailed","配置未保存"},{"Updated","已验证并切换"},{"Cancelled","已取消"}
        };
        private static readonly string[] Outcomes=new[]{"passed","failed","restored","swapped","tested","rollback","blocked","cancelled"}
            .Concat(ExternalResults).Concat(NodeSyncOutcomes.Keys).Distinct().ToArray();
        private static readonly string[] Actions={"none","retest","edit_route","check_login","restart_core","reset_core_cache"};
        private static string Map(string key,string[] allowed) {return allowed.Contains(key)?key:"unknown";}
        private static string FileAt(string root){return Path.Combine(root,"repair","events.jsonl");}
        internal static void Record(string root,string eventId,string action,string outcome)
        {
            if(!ExternalEvents.Contains(eventId) || !Actions.Contains(action) || !ExternalResults.Contains(outcome)) return;
            Append(root,eventId,new RepairReport(false){Mode="unknown",Stage="event",Action=action,Outcome=outcome,Core="unknown"});
        }
        internal static void RecordChrome(string root,string ev,string stage)
        {
            if(ev!="chrome_lock" && ev!="chrome_retry" && ev!="chrome_ready" && ev!="chrome_hold" && ev!="chrome_resume") return;
            Append(root,ev,new RepairReport(false){Mode="unknown",Stage=stage,Action="none",
                Core="unknown",Outcome=ev=="chrome_ready" || ev=="chrome_resume" ? "success" : ev=="chrome_hold" ? "started" : "failed"});
        }

        internal static void RecordNodeSync(string root,bool manual,string result,int oldPort,int newPort,long elapsedMs)
        {
            if(!NodeSyncOutcomes.ContainsKey(result)) return;
            Append(root,manual?"node_sync_manual":"node_sync_auto",new RepairReport(true) {
                Stage="node_sync",Action="none",Outcome=result,OldPort=oldPort,NewPort=newPort,ElapsedMs=elapsedMs
            });
        }
        internal static void ApiError(string root,string kind)
        {
            string stage;int code=0;
            switch(kind)
            {
                case "dns":stage="api_dns";break;case "connect":stage="api_connect";break;case "tls":stage="api_tls";break;
                case "timeout":stage="api_timeout";break;case "backup_proxy":stage="api_backup_proxy";break;
                case "malformed":case "invalid_response":stage="api_response";break;case "transport":stage="api_transport";break;
                case "configuration":stage="api_config";break;
                case "vault_locked":case "vault_permission":stage=kind;break;
                default:
                    if(kind==null || kind.Length!=8 || !kind.StartsWith("http_",StringComparison.Ordinal) ||
                        !int.TryParse(kind.Substring(5),NumberStyles.None,CultureInfo.InvariantCulture,out code) || code<300 || code>599) return;
                    stage="api_http";break;
            }
            Append(root,"ai_consult",new RepairReport(false) {Mode="unknown",Stage=stage,Action="none",Core="unknown",
                Outcome=code==429?"rate_limited":"failed",StatusCode=code});
        }
        private static void LostRecord(string root)
        {lock(gate){int n;lost.TryGetValue(root,out n);lost[root]=n==Int32.MaxValue?n:n+1;}}
        private static string WriteWarning(string root)
        {lock(gate){int n;return lost.TryGetValue(root,out n)?"本次运行有 "+n+" 条维修记录未能写入磁盘，请检查助手数据目录的空间和写入权限。"+Environment.NewLine:"";}}
        internal static void Append(string root,string ev,RepairReport r)
        {
            try
            {
                var row=new Dictionary<string,object> {
                    {"utc",DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture)},{"event",Map(ev,Events)},{"mode",Map(r.Mode,Modes)},
                    {"config",Map(r.Config,Configs)},{"core",Map(r.Core,Cores)},{"stage",Map(r.Stage,Stages)},{"result",Map(r.Outcome,Outcomes)},
                    {"reason",Map(r.Reason,Reasons)},
                    {"action",Map(r.Action,Actions)},{"http",Math.Max(0,Math.Min(599,r.StatusCode))},{"ms",Math.Max(0,Math.Min(86400000,r.ElapsedMs))}
                };
                if(r.Probe!=null)
                {
                    row["proxyMs"]=r.Probe.ProxyMs;
                    if(r.Probe.TlsMs>=0) row["tlsMs"]=r.Probe.TlsMs;
                    if(r.Probe.ServiceMs>=0) row["serviceMs"]=r.Probe.ServiceMs;
                }
                if(r.Stage=="node_sync")
                {
                    if(r.OldPort>=1 && r.OldPort<=65535) row["oldPort"]=r.OldPort;
                    if(r.NewPort>=1 && r.NewPort<=65535) row["newPort"]=r.NewPort;
                }
                string line=new JavaScriptSerializer().Serialize(row)+Environment.NewLine;
                string path=FileAt(root);
                lock(gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if(File.Exists(path) && new FileInfo(path).Length+Utf8.GetByteCount(line)>MaxBytes)
                    {
                        if(File.Exists(path+".1")) File.Replace(path,path+".1",null); else File.Move(path,path+".1");
                    }
                    File.AppendAllText(path,line,Utf8);
                }
            }
            catch(IOException) {LostRecord(root);} catch(UnauthorizedAccessException) {LostRecord(root);}
        }
        private static string Translate(string id)
        {
            string nodeResult;
            if(NodeSyncOutcomes.TryGetValue(id,out nodeResult)) return nodeResult;
            switch(id) {
                case "service_probe":return "Codex 服务响应";
                case "observed":return "发现异常";case "model":return "模型校验";case "launch":return "桌面启动";case "diagnose":return "诊断";case "retest":return "复测";case "reset_core_cache":return "恢复内核缓存";case "restart_core":return "重启内核";
                case "passed":return "通过";case "failed":return "未通过";case "restored":return "已恢复";case "swapped":return "已切换";case "tested":return "已验证";
                case "rollback":return "保留原线路";case "blocked":return "未执行";case "cancelled":return "已取消";
                case "manual_detect":return "手动诊断";case "auto_detect":return "自动诊断";case "ai_consult":return "AI 建议";
                case "ai_repair":return "AI 修复";case "local_repair":return "本机修复";case "repair_verify":return "修复后复测";case "exit":return "固定出口";
                case "node_sync_manual":return "手动更新节点";case "node_sync_auto":return "自动更新节点";case "node_sync":return "Clash 缓存";
                case "port_fault":return "确认入口持续异常";case "port_provider":return "核对官网线路";case "port_login":return "核对官网登录";
                case "port_submit":return "提交端口更换";case "port_receipt":return "核实端口更换";case "port_verify":return "刷新并核验新端口";
                case "requested":return "请求操作";case "applied":return "执行操作";case "skipped":return "已跳过";
                case "settings_saved":return "保存设置";case "recovered":return "线路恢复";case "success":return "成功";
                case "chrome_hold":return "暂停账号流量，正在复核";case "chrome_resume":return "复核通过，原窗口已恢复";
                case "chrome_lock":return "锁定 Chrome 账号";case "chrome_retry":return "Chrome 专线重试";
                case "chrome_ready":return "Chrome 专线已就绪";case "chrome_timeout":return "Chrome 专线检测超时";
                case "chrome_probe":return "两处 Chrome 专线检测均失效";case "chrome_http":return "检测站响应异常";
                case "chrome_listener":return "Chrome 转发监听停止";case "chrome_policy":return "Chrome 账号保护策略失效";
                case "chrome_browser":return "受管 Chrome 进程退出";case "chrome_guard":return "Chrome 账号看护退出";
                case "chrome_start":return "Chrome 账号启动失败";
                case "unavailable":return "暂不可用";case "started":return "开始";case "declined":return "已拒绝";case "rate_limited":return "受到频率限制";
                case "none":return "无需操作";case "edit_route":return "修改线路";case "check_login":return "检查登录";
                case "api_dns":return "API 域名解析失败";case "api_connect":return "API 连接失败";case "api_tls":return "API TLS 握手失败";
                case "api_timeout":return "API 请求超时";case "api_backup_proxy":return "备用代理连接失败";case "api_response":return "API 响应格式异常";
                case "api_transport":return "API 传输中断";case "api_config":return "AI 服务配置异常";case "api_http":return "API 响应";
                case "vault_locked":return "Luma Vault 已锁定";case "vault_permission":return "保险库授权待核对";
                case "auth_required":return "代理认证被拒绝";case "refused":return "连接被拒绝";case "timeout":return "超时";
                case "config":return "配置";case "core":return "内核";case "local":return "本地转发";case "tunnel":return "代理隧道";case "tls":return "TLS";case "service":return "服务";
                default:return "未知";
            }
        }
        private static int JournalPort(Dictionary<string,string> data,string key)
        {
            string value; int port;
            return data.TryGetValue(key,out value) && Int32.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out port) &&
                port>=1 && port<=65535 ? port : 0;
        }
        public static string History(string root,int limit)
        {
            limit=Math.Min(200,Math.Max(0,limit));
            try
            {
                var list=new List<string>();string path=FileAt(root);
                lock(gate) foreach(string file in new[]{path+".1",path})
                {
                    if(!File.Exists(file) || new FileInfo(file).Length>MaxBytes) continue;
                    foreach(string line in File.ReadAllLines(file,Utf8))
                    {
                        if(line.Length>1024) continue;
                        try
                        {
                            var data=new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(line);
                            DateTime utc;
                            int http,ms;
                            if(!DateTime.TryParseExact(data["utc"],"o",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out utc) ||
                                !Events.Contains(data["event"]) || !Outcomes.Contains(data["result"]) || !Stages.Contains(data["stage"]) ||
                                !int.TryParse(data["http"],out http) || http<0 || http>599 ||
                                !int.TryParse(data["ms"],out ms) || ms<0 || ms>86400000) continue;
                            string reason;
                            string hint=data.TryGetValue("reason",out reason) && Reasons.Contains(reason) && reason!="unknown"?" · "+Translate(reason):"";
                            if(data["stage"]=="api_http")
                                hint=http==401?" · API 凭据未通过":http==403?" · API 访问被拒绝":http==429?" · API 限流":http>=500?" · 服务端错误":"";
                            if(data["stage"]=="node_sync")
                            {
                                int oldPort=JournalPort(data,"oldPort"), newPort=JournalPort(data,"newPort");
                                if(oldPort>0 && newPort>0 && oldPort!=newPort) hint=" · 端口 "+oldPort+" → "+newPort;
                            }
                            string[] fields={"proxyMs","tlsMs","serviceMs"};
                            string[] names={"接入代理","建立加密连接","等待响应"};
                            for(int i=0;i<fields.Length;i++)
                            {
                                string raw;
                                int duration;
                                if(!data.TryGetValue(fields[i],out raw) || !Int32.TryParse(raw,out duration) || duration<0 || duration>86400000) break;
                                hint+=" · "+names[i]+" "+RouteResult.Duration(duration);
                            }
                            list.Add(utc.ToLocalTime().ToString("MM-dd HH:mm:ss")+"  "+Translate(data["event"])+" · "+Translate(data["result"])+
                                " · "+(data["stage"]=="event"?Translate(Map(data["action"],Actions)):Translate(data["stage"]))+
                                (http>0?" HTTP "+http:"")+hint+(data["stage"]=="event" || data["stage"].StartsWith("api_",StringComparison.Ordinal)?"":" · "+ms+" ms"));
                        }
                        catch(ArgumentException){} catch(InvalidOperationException){} catch(KeyNotFoundException){} catch(NullReferenceException){}
                    }
                }
                list.Reverse();
                return WriteWarning(root)+(list.Count==0?"暂无维修记录。":String.Join(Environment.NewLine,list.Take(limit)));
            }
            catch(IOException){return WriteWarning(root)+"维修日志暂时不可读。";} catch(UnauthorizedAccessException){return WriteWarning(root)+"维修日志暂时不可读。";}
        }
    }
}
