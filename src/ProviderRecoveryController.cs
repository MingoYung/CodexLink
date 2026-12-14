using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Forms=System.Windows.Forms;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        PortRecovery portRecovery;
        readonly VaultProviderClient vaultProvider=new VaultProviderClient();
        RecoveryTarget recoveryTarget;
        ProviderPortal providerLogin;
        Forms.ToolStripMenuItem providerLoginItem,providerVaultItem,providerRotateItem;
        DateTime nextProviderCheck=DateTime.UtcNow.AddSeconds(22);
        string providerProgress="";
        bool providerNeedsLogin,providerNeedsVault;

        void InitializeProviderRecovery()
        {
            try {portRecovery=new PortRecovery(root);}
            catch(Exception) {providerProgress="自动换端口记录无法读取。请检查助手数据目录。";}
            RefreshRecoveryTarget();
            view.ProviderLoginRequested+=OpenProviderLogin;
            view.ProviderVaultRequested+=RequestProviderVault;
            view.ProviderRotateRequested+=RequestPortRotation;
            view.ProviderEnabledRequested+=SetProviderEnabled;
        }

        void RefreshRecoveryTarget()
        {
            recoveryTarget=portRecovery==null?null:RecoveryTarget.From(settings);
        }

        bool ProviderIsWaiting()
        {
            var target=recoveryTarget;
            return target!=null && portRecovery.Phase(target.Key)==RotationPhase.Waiting;
        }

        void UpdateProviderActions()
        {
            bool applicable=recoveryTarget!=null && portRecovery!=null;
            bool enabled=applicable && portRecovery.Enabled(recoveryTarget.Key);
            view.SetProviderControls(applicable,enabled,!busy && !closed && !exiting && providerLogin==null);
            bool canRotate=applicable && portRecovery.CanSubmit(recoveryTarget.Key,true);
            bool ready=canRotate && !busy && !closed && !exiting && !chromeChanging && providerLogin==null;
            string note=canRotate?"先读取官网订阅和复测入口，需要更换时才向官网申请。":
                "前一次更换仍在处理或冷却。已有新端口时可再同步。";
            view.SetProviderRotation(ready,note);
            if(providerRotateItem!=null)
            {
                providerRotateItem.Visible=applicable;
                providerRotateItem.Enabled=ready;
                providerRotateItem.ToolTipText=note;
            }
            if(providerLoginItem!=null) providerLoginItem.Enabled=applicable && !busy && !closed && !exiting && providerLogin==null;
            if(providerVaultItem!=null) providerVaultItem.Enabled=applicable && !busy && !closed && !exiting;
            DisplayProviderProgress();
        }

        void RequestPortRotation()
        {
            var target=recoveryTarget;
            if(target==null || busy || closed || exiting || chromeChanging || providerLogin!=null ||
               !portRecovery.CanSubmit(target.Key,true)) return;
            providerProgress="正在读取官网订阅，核对是否需要更换端口。";
            DisplayProviderProgress();
            Begin(token=>RecoveryCycle(target,RotationPhase.Watching,token,true));
        }

        void SetProviderEnabled(bool enabled)
        {
            if(recoveryTarget==null || portRecovery==null || busy || exiting || closed) return;
            try
            {
                portRecovery.SetEnabled(recoveryTarget.Key,enabled);
                providerProgress="";
                if(enabled && !Directory.Exists(Path.Combine(root,"provider-browser")))
                {
                    providerNeedsVault=true;
                    providerProgress="允许 Luma Vault 使用当前固定出口的官网账号后可自动重登。";
                }
                if(!enabled) providerNeedsVault=providerNeedsLogin=false;
                nextProviderCheck=DateTime.UtcNow;
            }
            catch(IOException) {providerProgress="换端口设置暂时无法保存。";}
            catch(UnauthorizedAccessException) {providerProgress="换端口设置暂时无法保存。";}
            catch(InvalidOperationException) {providerProgress="前一次更换仍在等待或冷却。";}
            UpdateProviderActions();
        }

        void RequestProviderVault()
        {
            if(recoveryTarget==null || busy || closed || exiting) return;
            var target=recoveryTarget;
            Begin(async delegate(CancellationToken token)
            {
                try
                {
                    if(!await vaultProvider.RequestApproval(target,token))
                    {
                        providerNeedsVault=true;
                        providerProgress="请在 Luma Vault 的「AI 连接」确认当前固定出口的操作。";
                    }
                    else
                    {
                        var result=await vaultProvider.Execute(target,false,token);
                        providerNeedsVault=false;
                        providerNeedsLogin=false;
                        providerProgress=result.State=="ready"?"保险库已验证官网账号和当前固定出口。":VaultProviderMessage(result.State);
                        if(result.State=="ready") RecordRecovery("port_login","success");
                        nextProviderCheck=DateTime.UtcNow;
                    }
                }
                catch(RepairAiException error)
                {
                    providerNeedsVault=true;
                    providerProgress=VaultProviderError(error);
                }
                finally {DisplayProviderProgress();}
            });
        }

        async void OpenProviderLogin()
        {
            if(recoveryTarget==null || providerLogin!=null || closed || exiting || busy) return;
            var target=recoveryTarget;
            providerProgress="正在连接专线官网登录页…";
            var token=shutdown.Token;
            try
            {
                using(var portal=new ProviderPortal(root,true,view.Window))
                {
                    providerLogin=portal;
                    UpdateProviderActions();
                    await portal.Start(token);
                    var result=await portal.WaitForLogin(target,token);
                    providerNeedsLogin=result.State!="ready";
                    providerProgress=providerNeedsLogin?"尚未确认官网会话。请登录能管理此固定出口的账号。":"官网会话已验证。";
                    if(!providerNeedsLogin)
                    {
                        RecordRecovery("port_login","success");
                        nextProviderCheck=DateTime.UtcNow;
                    }
                }
            }
            catch(OperationCanceledException) {providerProgress="官网登录等待已结束。";}
            catch(Exception) {providerProgress="官网登录窗口暂不可用。请检查本机 WebView2 和网络。";}
            finally {providerLogin=null; if(!closed) UpdateProviderActions();}
        }

        void RecordRecovery(string step,string result)
        {
            RepairEngine.Record(root,step,"none",result);
            RefreshHistory();
        }

        void DisplayProviderProgress()
        {
            var target=recoveryTarget;
            bool active=target!=null && (portRecovery.Enabled(target.Key) || portRecovery.HasSubmission(target.Key));
            string time="", status=providerProgress;
            if(active)
            {
                switch(portRecovery.Phase(target.Key))
                {
                    case RotationPhase.Waiting:
                        status="新端口等待生效"; time=portRecovery.Countdown(target.Key); break;
                    case RotationPhase.Refresh:
                        status="正在刷新订阅并验证新端口"; break;
                    case RotationPhase.Reconcile:
                        if(!providerNeedsLogin && !providerNeedsVault) status="正在核实官网更换结果"; break;
                }
            }
            view.SetProviderProgress(status,time,target!=null && (providerNeedsLogin || providerNeedsVault),
                !busy && providerLogin==null && !exiting,providerNeedsVault);
        }

        void PollProviderRecovery()
        {
            DisplayProviderProgress();
            var target=recoveryTarget;
            if(target==null || (!portRecovery.Enabled(target.Key) && !portRecovery.HasSubmission(target.Key)) ||
                busy || exiting || closed ||
                providerLogin!=null || chromeChanging || DateTime.UtcNow<nextProviderCheck) return;
            var phase=portRecovery.Phase(target.Key);
            if(phase==RotationPhase.Waiting) return;
            nextProviderCheck=DateTime.UtcNow.AddSeconds(75);
            Begin(token=>RecoveryCycle(target,phase,token));
        }

        async Task RecoveryCycle(RecoveryTarget target,RotationPhase phase,CancellationToken token,bool manual=false)
        {
            try
            {
                switch(phase)
                {
                    case RotationPhase.Expired:
                        portRecovery.Complete(target.Key);
                        providerProgress="已停止本轮刷新。新节点未通过验证，详情见维修日志。";
                        RecordRecovery("port_verify","failed");
                        return;
                    case RotationPhase.Refresh:
                        await RefreshAfterRotation(target,token);
                        return;
                    case RotationPhase.Reconcile:
                        await VisitProvider(target,true,token);
                        return;
                }
                if(!manual && !await VerifyExistingFailure(target,false,token)) return;
                var subscription=await target.Profile.DownloadNodes(token);
                RecordQuota(target.Profile,subscription);
                var sync=await SyncNode(false,false,token,subscription.Nodes);
                if(sync.Status==NodeSyncStatus.Updated)
                {
                    providerProgress="已从官网订阅恢复同一固定出口。";
                    portRecovery.ClearObservation(target.Key);
                    return;
                }
                if(sync.NewPort!=0 && sync.NewPort!=target.Port)
                {
                    portRecovery.ClearObservation(target.Key);
                    providerProgress="官网已发布新端口，验证暂未通过。稍后可点「同步已换端口」。";
                    return;
                }
                if(phase==RotationPhase.CoolingDown)
                {
                    providerProgress="官网更换仍在冷却。助手会继续检查可用订阅。";
                    return;
                }
                if(manual && !await VerifyExistingFailure(target,true,token)) return;
                if(!PlanAllowsRotation(subscription) || sync.Candidate==null || sync.NewPort!=target.Port ||
                    (sync.Status!=NodeSyncStatus.Unchanged && sync.Status!=NodeSyncStatus.ProbeFailed) ||
                    !await RecoveryTarget.CandidateRefusesOrTimesOut(sync.Candidate,token))
                {
                    portRecovery.ClearObservation(target.Key);
                    providerProgress="当前检测结果不足以申请更换端口。可在维修日志查看线路检查结果。";
                    return;
                }
                if(!manual && !portRecovery.ObserveFailure(target.Key))
                {
                    providerProgress="入口故障确认中，稍后复测。";
                    nextProviderCheck=DateTime.UtcNow.AddSeconds(48);
                    return;
                }
                RecordRecovery("port_fault","success");
                await VisitProvider(target,false,token,manual);
            }
            catch(OperationCanceledException) {throw;}
            catch(Exception)
            {
                if(portRecovery.HasSubmission(target.Key))
                {
                    providerProgress="本轮正在核实或刷新，助手会继续检查。";
                    nextProviderCheck=DateTime.UtcNow.AddSeconds(55);
                }
                else
                {
                    providerProgress=manual?"本轮检查未完成。当前线路配置已保留。":"自动诊断未完成，稍后复查。";
                    nextProviderCheck=DateTime.UtcNow.AddMinutes(2);
                }
                RecordRecovery("port_provider","failed");
            }
            finally {DisplayProviderProgress();}
        }

        async Task<bool> VerifyExistingFailure(RecoveryTarget target,bool manual,CancellationToken token)
        {
            if(!await target.EntryRefusesOrTimesOut(token))
            {
                portRecovery.ClearObservation(target.Key);
                if(manual) providerProgress="现有入口可达，保留当前端口。可使用「测试连接」再查服务响应。";
                else if(!providerNeedsLogin && !providerNeedsVault) providerProgress="";
                return false;
            }
            var current=await nodeSync.InspectCurrent(settings,root,token);
            if(!current.Success && NodeSync.IsTransportFailure(current.Stage,current.StatusCode)) return true;
            portRecovery.ClearObservation(target.Key);
            if(manual) providerProgress="本轮未确认入口故障，已保留当前端口。";
            return false;
        }

        static bool PlanAllowsRotation(SubscriptionSnapshot subscription)
        {
            return subscription.Usage.Remaining>0 &&
                (!subscription.Usage.Expires.HasValue || subscription.Usage.Expires.Value>DateTimeOffset.Now);
        }

        async Task VisitProvider(RecoveryTarget target,bool submitted,CancellationToken token,bool manual=false)
        {
            bool fallback=false;
            try
            {
                var answer=await ProviderPortFlow.Visit(portRecovery,target,submitted,async (rotate,cancel)=>
                {
                    var result=await vaultProvider.Execute(target,rotate,cancel);
                    if(result.Reauthenticated) RecordRecovery("port_login","success");
                    providerNeedsLogin=providerNeedsVault=false;
                    return result;
                },target.EntryRefusesOrTimesOut,()=>ReserveRotation(target,manual),token);
                switch(answer.State)
                {
                    case "accepted": case "changed": case "observed":
                        ReportConfirmation();
                        break;
                    case "uncertain":
                        RecordRecovery("port_receipt","unavailable");
                        break;
                    case "reconciling":
                        break;
                    case "recovered":
                        portRecovery.ClearObservation(target.Key);
                        providerProgress="";
                        break;
                    default:
                        providerProgress=VaultProviderMessage(answer.State);
                        RecordRecovery("port_provider","blocked");
                        break;
                }
            }
            catch(RepairAiException error)
            {
                providerNeedsVault=true;
                providerProgress=VaultProviderError(error);
                RecordRecovery("port_login","blocked");
                // A previously linked browser can still serve existing users.
                // Never send there after the vault might have submitted a replacement.
                fallback=(submitted || !portRecovery.HasSubmission(target.Key)) &&
                    (error.Kind=="configuration" || error.Kind=="vault_permission" || error.Kind=="vault_locked") &&
                    Directory.Exists(Path.Combine(root,"provider-browser"));
            }
            if(fallback) await VisitProviderInBrowser(target,submitted,token,manual);
        }

        static string VaultProviderError(RepairAiException error)
        {
            if(error.Kind=="vault_locked") return "请解锁 Luma Vault，并允许它在后台提供已授权的操作。";
            if(error.Kind=="configuration") return "需要支持官网自动重登的 Luma Vault。";
            return "请在 Luma Vault 检查官网账号和固定出口授权。";
        }

        static string VaultProviderMessage(string state)
        {
            if(state=="login_rejected") return "官网未接受账号。请在 Luma Vault 核对已保存的登录信息。";
            if(state=="portal_blocked" || state=="session_expired") return "官网暂未允许这次登录，请查看官网提示。";
            if(state=="cooldown") return "官网更换端口仍在冷却，将继续检查可用订阅。";
            if(state=="expired") return "官网显示固定出口套餐已到期。";
            if(state=="ambiguous" || state=="not_found") return "官网无法唯一匹配当前固定出口。";
            return "暂未取得官网操作结果，将继续核对。";
        }

        void ReserveRotation(RecoveryTarget target,bool manual)
        {
            var saved=Settings.Read(root,settings.UseRegularData);
            if(saved.NodeJson!=settings.NodeJson || saved.NodeName!=settings.NodeName ||
               saved.ClashProfileFile!=settings.ClashProfileFile || recoveryTarget==null ||
               recoveryTarget.Key!=target.Key || recoveryTarget.Port!=target.Port)
                throw new InvalidOperationException("当前线路在官网确认前已变化。");
            portRecovery.BeginSubmission(target.Key,target.Port,manual);
            RecordRecovery("port_submit","started");
        }

        async Task VisitProviderInBrowser(RecoveryTarget target,bool submitted,CancellationToken token,bool manual)
        {
            using(var portal=new ProviderPortal(root,false))
            {
                await portal.Start(token);
                var page=await portal.Inspect(target,token);
                if(page.State=="login")
                {
                    if(!providerNeedsLogin) RecordRecovery("port_login","blocked");
                    providerNeedsLogin=true;
                    providerProgress=submitted?"请登录官网以核实已提交的更换。":"请先完成官网账号授权，再申请更换端口。";
                    return;
                }
                providerNeedsLogin=false;
                if(page.State!="ready")
                {
                    providerProgress="官网未确认这条可用的固定出口线路。";
                    RecordRecovery("port_provider","blocked");
                    return;
                }
                if(submitted)
                {
                    if(page.Port!=portRecovery.OldPort) ConfirmRotation(target,10);
                    return;
                }
                if(page.Port!=target.Port)
                {
                    ReserveRotation(target,manual);
                    ConfirmRotation(target,10);
                    return;
                }
                if(!await target.EntryRefusesOrTimesOut(token))
                {
                    portRecovery.ClearObservation(target.Key);
                    providerProgress="";
                    return;
                }
                providerProgress="正在官网提交更换端口…";
                DisplayProviderProgress();
                var receipt=await portal.Rotate(target,()=>ReserveRotation(target,manual),token);
                if(receipt.State=="accepted") ConfirmRotation(target,receipt.Minutes);
                else if(portRecovery.HasSubmission(target.Key)) RecordRecovery("port_receipt","unavailable");
                else providerProgress="官网按钮与当前线路未能匹配。";
            }
        }

        void ConfirmRotation(RecoveryTarget target,int minutes)
        {
            portRecovery.Confirm(target.Key,minutes);
            ReportConfirmation();
        }

        void ReportConfirmation()
        {
            providerProgress="官网确认新端口，等待生效。";
            nextProviderCheck=DateTime.UtcNow;
            RecordRecovery("port_receipt","success");
            DisplayProviderProgress();
        }

        async Task RefreshAfterRotation(RecoveryTarget target,CancellationToken token)
        {
            portRecovery.MarkFirstRefresh(target.Key);
            var subscription=await target.Profile.DownloadNodes(token);
            RecordQuota(target.Profile,subscription);
            int oldPort=portRecovery.OldPort;
            var sync=await SyncNode(false,false,token,subscription.Nodes,oldPort);
            if(sync.Status==NodeSyncStatus.Updated ||
                (sync.Status==NodeSyncStatus.Unchanged && sync.NewPort==target.Port && target.Port!=oldPort &&
                (await nodeSync.InspectCurrent(settings,root,token)).Success))
            {
                portRecovery.Complete(target.Key);
                providerProgress="新端口已验证并启用。";
                RecordRecovery("port_verify","success");
            }
            else nextProviderCheck=DateTime.UtcNow.AddSeconds(38);
        }
    }
}
