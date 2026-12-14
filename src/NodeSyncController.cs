using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        readonly NodeSync nodeSync = new NodeSync();
        readonly Forms.ToolStripMenuItem nodeSyncItem;
        DateTime nextNodePoll = DateTime.UtcNow.AddSeconds(20);

        void UpdateNodeSyncActions(bool available)
        {
            bool bound=NodeSync.IsBound(settings);
            bool waiting=ProviderIsWaiting();
            bool usesProvider=recoveryTarget!=null;
            view.SetNodeSync(available && !chromeChanging && !waiting,bound,usesProvider);
            nodeSyncItem.Text="同步节点配置";
            nodeSyncItem.Enabled=available && !chromeChanging && bound && !waiting;
        }

        void RequestNodeSync()
        {
            if(chromeChanging || ProviderIsWaiting() || !NodeSync.IsBound(settings)) return;
            Begin(token=>SyncNode(true,false,token));
        }

        async Task<NodeSyncResult> SyncPublishedPort(RecoveryTarget target,bool manual,CancellationToken token)
        {
            if(manual) view.SetStatus("正在读取官网订阅","查找当前固定出口已发布的入口端口。","busy");
            SubscriptionSnapshot subscription;
            try {subscription=await target.Profile.DownloadNodes(token);}
            catch(Exception error)
            {
                if(!(error is WebException || error is IOException || error is FormatException)) throw;
                token.ThrowIfCancellationRequested();
                RecordRecovery("port_subscription","failed");
                var unavailable=new NodeSyncResult {Status=NodeSyncStatus.SubscriptionUnavailable};
                if(manual) view.SetStatus("暂时读不到官网订阅",NodeSyncDetail(unavailable),"error");
                return unavailable;
            }
            RecordQuota(target.Profile,subscription);
            var result=await SyncNode(manual,false,token,subscription.Nodes);
            if(result.Status==NodeSyncStatus.Updated) providerProgress="";
            return result;
        }

        void PollNodeChanges()
        {
            if(busy || exiting || closed || chromeChanging || ProviderIsWaiting() || view.InSettings || DateTime.UtcNow<nextNodePoll) return;
            nextNodePoll=DateTime.UtcNow.AddSeconds(75);
            if(NodeSync.IsBound(settings)) Begin(token=>SyncNode(false,true,token));
        }

        async Task<NodeSyncResult> SyncNode(bool manual,bool poll,CancellationToken token,
            IList<ImportedNode> fetched=null,int? retiredPort=null)
        {
            if(fetched==null)
            {
                if(ProviderIsWaiting()) return new NodeSyncResult {Status=NodeSyncStatus.Deferred};
                if(!poll && recoveryTarget!=null) return await SyncPublishedPort(recoveryTarget,manual,token);
            }
            var lines=new List<PreparedLine.CoreChange>();
            if(tun!=null && tun.NodeChange!=null) lines.Add(tun.NodeChange);
            if(current!=null && desktopLine.Core!=null)
                lines.Add(new PreparedLine.CoreChange(desktopLine,current.Relay,desktopLine.Core,null));
            foreach(var browser in browsers.Values)
                if(browser.Line.Core!=null)
                lines.Add(new PreparedLine.CoreChange(browser.Line,browser.Session.Relay,browser.Line.Core,null));
            bool checking=false;
            if(manual && fetched==null) view.SetStatus("正在读取 Clash 缓存","查找当前固定出口的配置更新。","busy");
            NodeSyncResult result;
            try
            {
                result=await nodeSync.Run(settings,root,ClashProfiles.ProfileDirectory,lines,poll,delegate
                {
                    checking=true;
                    view.SetStatus(fetched==null?"正在核验新节点":"正在核验已发布的端口",
                        "正在验证 Codex 服务连通性和固定出口 IP。","busy");
                    view.SetTestInProgress(true);
                },token,fetched,retiredPort);
            }
            finally { if(checking) view.SetTestInProgress(false); }
            if(!poll || checking || result.Status==NodeSyncStatus.ProbeFailed)
            {
                RepairJournal.RecordNodeSync(root,manual,result.Status.ToString(),result.OldPort,result.NewPort,result.ElapsedMs);
                RefreshHistory();
            }
            nextNodePoll=DateTime.UtcNow.AddSeconds(result.Status==NodeSyncStatus.CurrentReachable?180:75);
            if(result.Status==NodeSyncStatus.Updated)
            {
                settings=result.Applied;
                RefreshRecoveryTarget();
                view.SetRouteLabel(settings.Label);
                recentFailure="";
                ClearFault();
                chromeReconnect.Restart();
                string detail=NodeSyncDetail(result,fetched!=null);
                if(tun!=null) detail+=" TUN 和已开启的服务共用更新后的线路。";
                string title=result.OldPort!=result.NewPort?"入口端口已同步":"节点配置已同步";
                view.SetStatus(title,detail,"ok");
                if(!manual && !view.Window.IsVisible) NotifyRepair(title,detail,"ok");
                if(current==null) view.SetRuntime("等待 Codex 转发","暂无托管进程","暂无失败记录");
            }
            else if(!token.IsCancellationRequested && (manual || (poll && checking)))
            {
                bool unchanged=result.Status==NodeSyncStatus.Unchanged;
                string title=fetched!=null?(unchanged?"官网订阅暂无端口更新":"端口同步未完成"):
                    (unchanged?"已是最新缓存":"节点同步未完成");
                view.SetStatus(title,NodeSyncDetail(result,fetched!=null),unchanged?"idle":"error");
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        static string NodeSyncDetail(NodeSyncResult result,bool fromProvider=false)
        {
            if(fromProvider)
            {
                if(result.Status==NodeSyncStatus.Unchanged)
                    return "官网订阅仍提供当前端口。刚在官网更换时，请等生效后再同步。";
                if(result.Status==NodeSyncStatus.NodeMissing || result.Status==NodeSyncStatus.Ambiguous || result.Status==NodeSyncStatus.Invalid)
                    return "官网订阅暂时没有唯一、有效的同出口配置。当前线路已保留。";
                if(result.Status==NodeSyncStatus.ProbeFailed)
                    return "官网已发布新配置，线路检测尚未通过。请稍后再同步。";
            }
            switch(result.Status)
            {
                case NodeSyncStatus.Unbound: return "请从 Clash 缓存导入带固定出口 IP 的节点。";
                case NodeSyncStatus.CacheUnavailable: return "原订阅的本地缓存暂时读不到。请在 Clash 刷新该订阅后重试。";
                case NodeSyncStatus.SubscriptionUnavailable: return "暂时读不到官网订阅，请稍后再同步。当前线路配置已保留。";
                case NodeSyncStatus.NodeMissing: return "缓存中没有找到当前固定出口节点。请刷新原订阅。";
                case NodeSyncStatus.Ambiguous: return "缓存中有多条同名候选。请在设置中核对要使用的节点。";
                case NodeSyncStatus.Invalid: return "缓存里的候选节点参数不完整。请刷新原订阅后重试。";
                case NodeSyncStatus.Unchanged: return "当前节点与 Clash 缓存一致。若服务商刚换入口，请先刷新该订阅。";
                case NodeSyncStatus.ProbeFailed: return "新节点未通过服务连通性检查，保留当前节点。";
                case NodeSyncStatus.ExitUnknown: return "暂时无法核实新节点的公网出口，保留当前节点。";
                case NodeSyncStatus.ExitChanged: return "新节点的公网出口与固定 IP 不符，保留当前节点。";
                case NodeSyncStatus.Deferred: return "线路正在收尾或设置已变化。稍后会重新检查，也可手动重试。";
                case NodeSyncStatus.SaveFailed: return "验证通过，保存失败。请检查助手数据目录权限和空间。";
                case NodeSyncStatus.Updated:
                    return (result.OldPort==result.NewPort?"已同步完整节点配置。":"入口端口 "+result.OldPort+" → "+result.NewPort+"。")+
                        "固定出口一致，Codex 服务已响应。";
                default: return "本轮节点检查已结束。";
            }
        }
    }
}
