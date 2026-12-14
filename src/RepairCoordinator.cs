using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        RepairView repair;
        RepairAiSettings api;
        RepairReport findings;
        string repairTitle = "等待检测", repairDetail = "先检查本机配置，再通过专用线路定位故障阶段。", repairTone = "idle";
        string advice = "", proposed = "none", apiLoadWarning = "", faultStage = "";
        bool repairWorking, autoQueued;
        DateTime lastAutomatic = DateTime.MinValue;

        void InitializeRepair()
        {
            api = RepairAiSettings.Load(root,out apiLoadWarning);
            if(apiLoadWarning.Length > 0) { repairTitle = "请检查维修 API 设置"; repairDetail = apiLoadWarning; repairTone = "error"; }
        }
        void OpenRepair()
        {
            if(exiting || closed) return;
            Show();
            tray.Text = "专线助手";
            if(repair == null)
            {
                var panel = new RepairView(view.Window);
                repair = panel;
                panel.Window.Closed += delegate { if(repair == panel) repair = null; };
                panel.DetectRequested += delegate { StartRepair(DetectOnly); };
                panel.OfflineRepairRequested += RestoreNetworking;
                panel.AskRequested += delegate
                {
                    if(!api.IsConfigured) { panel.ShowApiSettings(); panel.SetApiFeedback("填写维修服务的模型和凭据后保存，再询问 AI。"); return; }
                    StartRepair(token=>Consult(token,false,false));
                };
                panel.FixRequested += delegate
                {
                    if(!api.IsConfigured) { panel.ShowApiSettings(); panel.SetApiFeedback("选择维修 AI 并保存后即可运行修复。"); return; }
                    StartRepair(token=>Consult(token,false,true));
                };
                panel.ApplyRequested += ApplyRecommendation;
                panel.SaveApiRequested += SaveApi;
                panel.HistoryRequested += RefreshHistory;
                panel.GuideRequested += LoadGuide;
                DisplayApi(); RenderRepair(); RefreshHistory(); LoadGuide(); UpdateRepairActions();
            }
            repair.Window.Show();
            if(repair.Window.WindowState == WindowState.Minimized) repair.Window.WindowState = WindowState.Normal;
            repair.Window.Activate();
        }
        void DisplayApi()
        {
            if(repair == null) return;
            repair.SetApi(api.BaseUrl.Length == 0 ? "https://api.openai.com/v1" : api.BaseUrl,
                api.Model.Length == 0 ? "gpt-5.4-mini" : api.Model,api.HasKey,api.BackupProxyLabel,api.AutoAsk,api.UsesVault,api.AutoRepair);
            if(apiLoadWarning.Length > 0) repair.SetApiFeedback(apiLoadWarning);
        }
        void SaveApi()
        {
            if(busy || exiting || repair == null) return;
            try
            {
                var updated = repair.UseVault ? RepairAiSettings.SaveVault(root,repair.AutoAsk,repair.AutoRepair) :
                    RepairAiSettings.Save(root,repair.ApiBase,repair.ApiModel,repair.ApiKeyDraft,repair.BackupProxyDraft,repair.AutoAsk,false,repair.AutoRepair);
                api = updated; apiLoadWarning = ""; autoQueued = false;
                DisplayApi(); repair.SetApiFeedback(api.AutoRepair?"已开启自动诊断和修复。":"维修设置已保存。");
                RepairEngine.Record(root,"settings_saved","none","success");
                UpdateRepairActions(); RefreshHistory();
            }
            catch(Exception e) { repair.SetApiFeedback(e is ArgumentException ? e.Message : "设置未保存。请检查数据目录和服务参数。"); }
        }
        void RefreshHistory()
        { if(repair != null) repair.SetHistory(RepairEngine.History(root,80)); }
        void LoadGuide()
        {
            if(repair == null) return;
            using(var input = typeof(Controller).Assembly.GetManifestResourceStream("RepairGuide.txt"))
                if(input != null) using(var reader = new StreamReader(input)) repair.SetGuide(reader.ReadToEnd());
        }
        void RepairStatus(string title,string detail,string tone)
        {
            repairTitle = title; repairDetail = detail; repairTone = tone;
            if(repair != null) repair.SetStatus(title,detail,tone);
        }
        static string ActionName(string action)
        {
            switch(action)
            {
                case "retest": return "重新检测线路";
                case "restart_core": return "重建节点内核";
                case "reset_core_cache": return "恢复内核文件";
                case "edit_route": return "打开连接设置";
                case "check_login": return "测试模型回复";
                default: return "";
            }
        }
        string Impact()
        {
            switch(proposed)
            {
                case "restart_core": return RepairLine == null ? "启动临时内核验证该节点，完成后回收。" : "先验证新内核，再接入新连接。现有隧道可自然结束。";
                case "reset_core_cache": return "使用助手内置且校验过的文件恢复专用内核。";
                case "edit_route": return "核对上游地址、凭据或选择其他节点，保存后生效。";
                case "check_login": return "用专用 Codex 登录发起一轮校验，可能计入模型用量。";
                case "retest": return "重新验证代理隧道、TLS 和服务响应。";
                default: return "";
            }
        }
        bool CanApply()
        {
            return findings != null && proposed != "none" && findings.AvailableActions.Contains(proposed) &&
                !((proposed == "edit_route" || proposed == "reset_core_cache") && (tun!=null || HasActiveSessions));
        }
        void RenderRepair()
        {
            if(repair == null) return;
            repair.SetStatus(repairTitle,repairDetail,repairTone);
            repair.SetDiagnostic(findings == null ? "" : findings.Summary);
            repair.SetAdvice(advice);
            repair.SetAction(ActionName(proposed),Impact(),CanApply(),
                ((tun!=null || HasActiveSessions) && (proposed == "edit_route" || proposed == "reset_core_cache")) ? "请先关闭本次专线应用，再操作。" : "");
        }
        void UpdateRepairActions()
        {
            bool available = !busy && !exiting && !closed;
            if(repair != null)
            {
                repair.SetActions(available,available,available && CanApply(),available);
                repair.SetOfflineRepair(available && strictControls, tun!=null || tunChanging);
            }
            if(available && autoQueued)
                app.Dispatcher.BeginInvoke((Action)TryAutomatic);
        }
        void StartRepair(Func<CancellationToken,Task> action)
        {
            if(busy || exiting || closed) return;
            Begin(async delegate(CancellationToken token)
            {
                repairWorking = true;
                try { await action(token); }
                catch(OperationCanceledException) { RepairStatus("已取消维修","本次操作已结束。","idle"); }
                catch(Exception)
                {
                    RepairEngine.Record(root,"skipped","none","failed");
                    RepairStatus("维修操作未完成","请查看维修日志，或重新运行本机检测。","error");
                }
                finally { repairWorking = false; RenderRepair(); RefreshHistory(); }
            });
        }
        async Task DetectOnly(CancellationToken token)
        {
            RepairEngine.Record(root,"manual_detect","retest","started");
            await Detect(token);
        }
        async Task<bool> Detect(CancellationToken token)
        {
            advice = ""; proposed = "none"; findings = null;
            RepairStatus("正在检测","正在检查配置、节点内核、上游隧道和服务响应。","busy");
            RenderRepair();
            findings = await RepairEngine.DiagnoseAsync(settings,root,token,RepairLine,RepairRelay);
            bool synced=false;
            if(!findings.Success && NodeSync.IsTransportFailure(findings.Stage,findings.StatusCode) && NodeSync.IsBound(settings))
            {
                RepairStatus("正在核对节点更新","正在检查此线路绑定的 Clash 缓存。","busy");
                var sync=await SyncNode(false,false,token);
                synced=sync.Status==NodeSyncStatus.Updated;
                if(synced)
                    findings=await RepairEngine.DiagnoseAsync(settings,root,token,RepairLine,RepairRelay);
                findings.Summary+=" "+NodeSyncDetail(sync);
            }
            if(findings.Success && (faultStage == "model" || faultStage == "launch"))
            {
                bool launchFault = faultStage == "launch";
                findings.Summary += launchFault ? " 此前桌面启动失败，请核对主窗口的进程或路径提示，并在连接设置中检查程序位置。" :
                    " 此前未完成模型校验，服务探测无法确认专用账号能否回复。";
                findings.Action = launchFault ? "edit_route" : "check_login";
                findings.AvailableActions = findings.AvailableActions.Concat(new[]{findings.Action}).Distinct().ToArray();
            }
            proposed = findings.Action;
            string timing="整轮诊断 "+RouteResult.Duration(findings.ElapsedMs)+"，含本机检查。";
            if(findings.Probe!=null) timing+=Environment.NewLine+findings.Probe.Timing;
            RepairStatus(findings.Success ? "线路检测完成" : "检测发现异常",timing,findings.Success?"ok":"error");
            RenderRepair();
            return synced && findings.Success;
        }
        RepairDiagnostic Diagnostic(string observed)
        {
            string core = settings.NodeJson.Length == 0 ? "not_used" : RepairLine == null ? "stopped" :
                RepairLine.Core != null && RepairLine.Core.IsRunning ? "running" : "failed";
            if(findings.Core == "corrupt" || findings.Core == "unreadable") core = "failed";
            string stage = findings.Stage == "config" || findings.Stage == "core" ? "configuration" : findings.Stage;
            string outcome;
            switch(findings.StatusCode)
            {
                case 401: outcome = "auth_required"; break;
                case 403: outcome = "forbidden"; break;
                case 407: outcome = "refused"; break;
                case 429: outcome = "rate_limited"; break;
                default: outcome = findings.Success ? "success" : findings.StatusCode >= 500 && stage=="service" ? "server_error" :
                    stage == "tunnel" ? "unreachable":"failed"; break;
            }
            if(findings.Reason != "unknown" && !String.IsNullOrEmpty(findings.Reason)) outcome = findings.Reason;
            // A live model/launch failure can coexist with a passing anonymous probe.
            if(findings.Success && (observed == "model" || observed == "launch")) { stage=observed; outcome="failed"; }
            string local=ConfirmedRepair();
            if(local=="restart_core" || local=="reset_core_cache") {stage="configuration";outcome="failed";core="failed";}
            else if(findings.Success && stage=="service" && findings.StatusCode==401) outcome="success";
            return new RepairDiagnostic { Stage=stage,Outcome=outcome,CoreState=core,SessionState=tun!=null || HasActiveSessions?"running":"stopped",
                LocalAction=(!findings.Success || observed=="model" || observed=="launch")?findings.Action:"none",
                RouteKind=!settings.HasRoute ? "unknown" : settings.NodeJson.Length>0 ? "node" :
                    settings.Address.StartsWith("socks5:",StringComparison.OrdinalIgnoreCase) ? "socks5" : "http" };
        }
        string ConfirmedRepair()
        {
            var line=RepairLine;
            return findings==null?"none":findings.ConfirmedRepair(line!=null && line.Core!=null,tun!=null || HasActiveSessions);
        }
        async Task Consult(CancellationToken token,bool automatic,bool fix)
        {
            string observation = faultStage;
            RepairEngine.Record(root,automatic?"auto_detect":"manual_detect","retest","started");
            bool repaired=await Detect(token);
            token.ThrowIfCancellationRequested();
            if(repaired && (automatic || fix))
            {
                RepairStatus("节点已同步，复测通过",findings.Summary,"ok");
                return;
            }
            var inspectedSettings=settings;
            var inspectedLine=RepairLine;
            var inspectedCore=inspectedLine==null?null:inspectedLine.Core;
            string modelAction=null;
            RepairStatus("正在询问维修 AI","发送故障阶段、检测结果、线路类型、内核状态、会话状态和本机建议操作。","busy");
            RepairEngine.Record(root,"ai_consult","none","started");
            try
            {
                var answer = await RepairAi.AskAsync(api,Diagnostic(observation),token);
                token.ThrowIfCancellationRequested();
                bool allowed = findings.AvailableActions.Contains(answer.Action);
                advice = answer.Summary + (allowed ? "" : " 此操作不适用于当前线路，已保留本地建议。");
                if(allowed) proposed = answer.Action;
                modelAction=answer.Action;
                RepairEngine.Record(root,"ai_consult",modelAction,"success");
                RepairStatus("AI 建议已就绪","可核对本地结果，再决定是否执行建议。","ok");
                if(automatic && !fix) NotifyRepair("维修建议已就绪","打开「维修」可查看诊断依据和建议操作。","idle");
            }
            catch(RepairAiException e)
            {
                advice = ""; RepairEngine.RecordApiError(root,e.Kind);
                RepairStatus("维修 AI 暂不可用",e.Message + " 本地检查和可用操作已保留。","error");
                if(automatic && !fix) NotifyRepair("维修 AI 暂不可用","打开「维修」可查看本地检测与维修 API 的错误原因。","error");
            }
            catch(OperationCanceledException) { RepairEngine.Record(root,"ai_consult","none","cancelled"); throw; }
            if(!fix) return;
            token.ThrowIfCancellationRequested();
            if(settings!=inspectedSettings || RepairLine!=inspectedLine ||
                (inspectedLine!=null && inspectedLine.Core!=inspectedCore) || exiting || closed || tunChanging)
            {
                RepairStatus("线路状态已变化","请按当前线路重新检测。","idle");
                return;
            }
            string action=ConfirmedRepair();
            if(action!="none")
            {
                proposed=action;
                await RunRepair(action,token,true,modelAction==action);
            }
            else if(findings.Success && observation!="model" && observation!="launch")
            {
                proposed="none";
                RepairStatus("线路复测通过","当前未发现需要修复的本机线路故障。","ok");
            }
            else
                RepairStatus("需要手动处理",findings.Summary,"error");
            if(automatic) NotifyRepair(repairTitle,repairDetail,repairTone);
        }
        void NotifyRepair(string title,string detail,string tone)
        {
            if(repair != null || closed || exiting) return;
            view.SetStatus(title,detail,tone);
            tray.Text = "专线助手 · " + title;
            if(!view.Window.IsVisible)
                tray.ShowBalloonTip(5000,title,detail,System.Windows.Forms.ToolTipIcon.Info);
        }
        void ApplyRecommendation()
        {
            if(busy || exiting || !CanApply()) return;
            string action = proposed;
            if(action == "edit_route")
            {
                RepairEngine.Record(root,"requested",action,"success"); repair.Window.Close(); Show(); view.ShowSettings(); return;
            }
            if(action == "check_login")
            {
                RepairEngine.Record(root,"requested",action,"started"); repair.Window.Close(); Show(); ConfirmModel(); return;
            }
            if(action != "retest" && MessageBox.Show(repair.Window,Impact(),"确认" + ActionName(action),
                MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel) != MessageBoxResult.OK)
            { RepairEngine.Record(root,"skipped",action,"declined"); RefreshHistory(); return; }
            StartRepair(token=>RunRepair(action,token,false,false));
        }
        async Task RunRepair(string action,CancellationToken token,bool confirmedOnly,bool modelAction)
        {
            var route=settings;
            var line=RepairLine;
            var relay=RepairRelay;
            string source=modelAction?"ai_repair":confirmedOnly?"local_repair":"requested";
            RepairEngine.Record(root,source,action,"started");
            RepairStatus("正在" + ActionName(action),Impact(),"busy");
            Func<Uri,CancellationToken,Task> verifyExit=null;
            if(tun is GlobalTun || NodeSync.IsBound(route) || File.Exists(Path.Combine(root,"static-us-exit.txt")))
                verifyExit=(endpoint,stop)=>StaticExit.Verify(endpoint,route,root,stop);
            var result=await RepairEngine.ApplyAsync(action,route,root,line,relay,token,verifyExit,confirmedOnly);
            bool applied=result.Changed;
            string detail=result.Summary;
            if(action=="reset_core_cache" && result.Outcome=="restored")
            {
                RepairStatus("内核文件已恢复","正在复测线路。","busy");
                result=await RepairEngine.DiagnoseAsync(route,root,token,line,relay);
                detail+=" "+result.Summary;
            }
            if(applied) RepairEngine.Record(root,"repair_verify",action,result.Success?"success":"failed");
            RepairEngine.Record(root,source,action,result.Outcome=="skipped"?"skipped":result.Success?"success":"failed");
            findings=result; proposed=result.Action; advice="";
            string title=applied?(result.Success?"修复完成，复测通过":"已修复本机组件，线路复测失败"):
                result.Outcome=="skipped"?"复核时故障已恢复":result.Success?"线路复测通过":"维修未通过";
            RepairStatus(title,detail,result.Success?"ok":"error");
            if(result.Success) ClearFault();
        }
        void ResetRepairObservation()
        {
            findings = null; proposed = "none"; advice = ""; autoQueued = false; faultStage = "";
            RepairStatus("等待检测","当前会话或线路已更新，可重新检查。","idle"); RenderRepair();
        }
        void ClearFault(bool verifiedModel = false)
        {
            if(!verifiedModel && (faultStage == "model" || faultStage == "launch")) return;
            if(faultStage.Length > 0) RepairEngine.Record(root,"recovered","none","success");
            faultStage = ""; autoQueued = false;
        }
        void NoteFault(string stage)
        {
            if(closed || exiting || repairWorking || String.IsNullOrEmpty(stage) || faultStage == stage) return;
            faultStage = stage;
            RepairEngine.Observed(root,stage);
            if(api == null || !api.AutoAsk || !api.IsConfigured || DateTime.UtcNow-lastAutomatic < TimeSpan.FromMinutes(15)) return;
            autoQueued = true; UpdateRepairActions();
        }
        void TryAutomatic()
        {
            if(!autoQueued || busy || exiting || closed) return;
            autoQueued = false;
            if(!api.AutoAsk || !api.IsConfigured || faultStage.Length == 0) return;
            lastAutomatic = DateTime.UtcNow;
            StartRepair(token=>Consult(token,true,api.AutoRepair));
        }
    }
}
