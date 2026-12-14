using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal static class AdapterAdvice
    {
        internal static string Facts(CodexAdapter plan)
        {
            // Only validated version numbers, alignment and spacing. No links, paths, ports or file contents.
            return new JavaScriptSerializer().Serialize(new {
                version=plan.Version, previous=plan.Style,
                candidates=plan.Options.Select((file,i)=>new {id=i, style=CodexAdapter.Variant(file)}).ToArray()
            });
        }

        internal static int Parse(string text,int count)
        {
            if(String.IsNullOrWhiteSpace(text)) return -1;
            string id=text.Trim();
            return id.Length==1 && id[0]>='0' && id[0]<='7' && id[0]-'0'<count ? id[0]-'0' : -1;
        }

        internal static async Task<int> Ask(CodexAdapter plan,CancellationToken token)
        {
            var messages=new[]{
                new {role="system",content="为 Codex 插件选择最接近旧样式的候选项。优先保持左右位置，再比较边距。只返回一个候选的数字 id。缺少偏好或无法判断只返回 skip。"},
                new {role="user",content=Facts(plan)}
            };
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                var reply=await VaultRepairClient.InvokeAsync("use_credential",new {name="Deepseek",operation="文本对话",
                    arguments=new {model="deepseek-flash",messages=messages,max_tokens=640}},timeout.Token).ConfigureAwait(false);
                var data=new JavaScriptSerializer {MaxJsonLength=65536,RecursionLimit=16}.Deserialize<Dictionary<string,object>>(reply);
                return Parse(AdapterFiles.Field(data,"text"),plan.Options.Length);
            }
        }

        internal static bool Apply(string root,CodexAdapter fresh,string expected,int index)
        {
            if(index<0 || fresh.Selected>=0 || index>=fresh.Options.Length || fresh.Options.Length<2 ||
               String.IsNullOrEmpty(fresh.Style) || fresh.Fingerprint()!=expected) return false;
            foreach(string side in new[]{"-left","-right"})
                if(fresh.Style.StartsWith(side,StringComparison.Ordinal) &&
                    fresh.Options.Any(o=>CodexAdapter.Variant(o).StartsWith(side,StringComparison.Ordinal)) &&
                    !CodexAdapter.Variant(fresh.Options[index]).StartsWith(side,StringComparison.Ordinal)) return false;
            fresh.SaveChoice(root,index);
            return true;
        }
    }

    internal sealed partial class Controller
    {
        // Never auto-retry a failed launch, which could create a second window. On the
        // next click skip only the failed build. Updated files become eligible immediately.
        string lastPluginAttempt, failedPluginAttempt;
        void RememberPluginFailure()
        {
            if(String.IsNullOrEmpty(lastPluginAttempt)) return;
            failedPluginAttempt=lastPluginAttempt;
            view.SetAdaptation("下次用原版","Codex 插件未能打开窗口。再次启动将使用受保护的原版，插件更新后会重新匹配。",true);
        }

        void RequestAdaptation()
        {
            if(tunChanging || busy || exiting || closed) return;
            Begin(AdaptPlugins);
        }

        async Task AdaptPlugins(CancellationToken stop)
        {
            view.SetAdaptation("正在检查…","核对登录回跳、快捷方式和插件版本。",false);
            try
            {
                bool agReady=false,cdp=false,codexReady=false;
                string ai="",callback="",desktop="";
                bool callbackReady=false;
                var plan=await Task.Run(delegate {
                    try
                    {
                        string image=BrowserApp.Antigravity.Resolve();
                        agReady=true;
                        cdp=MonitorAdapter.Installed(image);
                        stop.ThrowIfCancellationRequested();
                        desktop=AntigravityDesktop.Adapt(image,cdp);
                        stop.ThrowIfCancellationRequested();
                        bool restored=AntigravityProtocol.EnsureRegistered(image,Path.Combine(root,"antigravity-protocol-original.txt"));
                        callback=restored?"已恢复登录回跳":"登录回跳正常";
                        callbackReady=true;
                    }
                    catch(OperationCanceledException) { throw; }
                    catch(InvalidOperationException e) { if(agReady) callback=e.Message; }
                    catch(IOException e) { if(agReady) callback=e.Message; }
                    catch(Exception) { if(agReady) callback="无法核对登录回跳，请检查当前用户的协议权限。"; }
                    try { string image=target.Resolve(settings.Executable); codexReady=ModelCheck.FindBundledCli(image)!=null; }
                    catch(Exception) { }
                    return CodexAdapter.Scan(root).AvoidFailedLaunch(failedPluginAttempt);
                },stop);
                stop.ThrowIfCancellationRequested();
                if(codexReady && !plan.Suppressed && plan.Selected<0 && plan.Options.Length>1 && !String.IsNullOrEmpty(plan.Style))
                {
                    var active=tun as GlobalTun;
                    if(TunReady && active!=null && !active.UsesSystemProxy)
                    {
                        view.SetAdaptation("正在校正…","DeepSeek 正在比较本机已核实的插件样式。",false);
                        try
                        {
                            var stamp=await Task.Run(()=>plan.Fingerprint(),stop);
                            int id=await AdapterAdvice.Ask(plan,stop);
                            stop.ThrowIfCancellationRequested();
                            if(TunReady && active==tun && await Task.Run(()=>AdapterAdvice.Apply(root,CodexAdapter.Scan(root),stamp,id),stop))
                                ai="DeepSeek 已选取相近样式。";
                            else ai="未采用 AI 建议。";
                        }
                        catch(Exception) { stop.ThrowIfCancellationRequested(); ai="AI 暂不可用，保留本地结果。"; }
                        plan=await Task.Run(()=>CodexAdapter.Scan(root),stop);
                    }
                    else ai="多个样式待选，开启 TUN 后可用 AI 校正。";
                }
                stop.ThrowIfCancellationRequested();
                bool plugin=codexReady && plan.Launcher!=null;
                string ag=cdp ? "CDP 已匹配" : agReady ? "使用标准启动" : "未核实安装";
                if(agReady) ag+="，"+callback.TrimEnd('。');
                if(!String.IsNullOrEmpty(desktop)) ag+="，"+desktop;
                bool reviewDesktop=!String.IsNullOrEmpty(desktop) && desktop!=AntigravityDesktop.Merged;
                bool blocked=agReady && !callbackReady;
                string codex=codexReady ? plan.Reason : "未找到桌面程序或配套组件";
                string details="Antigravity · "+ag+"\nCodex · "+codex+"\n"+ai+"下次从助手启动时生效，当前窗口不变。";
                string label=plugin && cdp ? "已匹配 2/2" : (plugin || cdp ? "已匹配 1/2" : "未匹配");
                if(blocked) label="检查回跳";
                else if(reviewDesktop) label="检查入口";
                view.SetAdaptation(label,details,blocked || reviewDesktop || !(cdp && plugin));
                view.SetBrowserStatus("Antigravity "+ag+"。Codex "+codex+"。"+ai,reviewDesktop || !(callbackReady && codexReady));
            }
            catch(Exception)
            {
                if(!closed) view.SetAdaptation("检查中断","可重新检查。当前会话未更改。",true);
                throw;
            }
        }
    }
}
