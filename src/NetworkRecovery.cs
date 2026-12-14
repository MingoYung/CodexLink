using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Windows.Forms;

namespace CodexLink
{
    // This path runs before the desktop singleton, settings, node import and web components.
    internal sealed class NetworkRecovery
    {
        internal const string Command="--repair-network";
        const string ElevatedCommand="--repair-network-machine";
        // The elevated child returns only a bounded count to this user's window.
        // Quiet mode keeps the conventional success/error exit codes.
        const int CountBase=120;
        int removed;
        bool ownerAcquired;
        const string Title="专线助手 · 离线修复";
        readonly List<string> details=new List<string>();
        internal bool Failed {get;private set;}
        internal bool Changed {get;private set;}
        internal string Message {get{return String.Join(Environment.NewLine,details);}}
        internal static bool Elevated
        {
            get
            {
                using(var identity=WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
        void Problem(string text)
        {
            Failed=true;
            details.Add(text);
        }
        void RepairMachine(bool manual)
        {
            try
            {
                int count=removed=TunFence.RecoverLegacyUnderOwner();
                Changed|=count!=0;
                details.Add(count==0 ? "未发现旧版专线规则。" : "已清理并复查 "+count+" 条旧版专线规则。");
                if(manual || count>0)
                {
                    bool flushed=TunFence.FlushDns();
                    if(!flushed && manual) Problem("DNS 缓存刷新失败，请稍后重试。");
                }
                if(manual)
                    foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
                        if(nic.Name.Equals("CodexLinkTun",StringComparison.OrdinalIgnoreCase) && nic.OperationalStatus==OperationalStatus.Up)
                            Problem("专线虚拟网卡仍在运行。请退出专线助手后重试，若仍在运行请重启电脑。");
            }
            catch(Exception error)
            {
                Problem("专线规则检查未完成。"+error.Message+" 请确认 Windows 基础筛选引擎 (BFE) 正在运行，再以管理员身份重试。");
            }
        }
        void RepairProxy()
        {
            try
            {
                bool restored=SystemProxyLease.RecoverStale();
                Changed|=restored;
                details.Add(restored ? "已还原接管前的 Windows 代理。" : "当前用户的代理无需还原。");
            }
            catch(Exception error) {Problem("系统代理恢复未完成。"+error.Message+" 请核对 Windows 代理设置。");}
        }
        internal static NetworkRecovery Run(bool manual,bool machineOnly=false)
        {
            var result=new NetworkRecovery();
            try
            {
                using(TunFence.AcquireGlobalOwner())
                {
                    result.ownerAcquired=true;
                    if(manual || Elevated) result.RepairMachine(manual);
                    if(!machineOnly) result.RepairProxy();
                }
            }
            catch(Exception error) {result.Problem(error.Message);}
            return result;
        }
        // Keep the user's WinINet/DPAPI state in their own session, even if UAC asks
        // for a different administrator account. Only the machine phase needs elevation.
        internal static NetworkRecovery Interactive()
        {
            if(Elevated) return Run(true);
            var result=Run(false);
            if(!result.ownerAcquired) return result;
            try
            {
                var info=new ProcessStartInfo(typeof(NetworkRecovery).Assembly.Location,ElevatedCommand)
                    {UseShellExecute=true,Verb="runas"};
                using(var child=Process.Start(info))
                {
                    child.WaitForExit();
                    int count=child.ExitCode-CountBase;
                    if(count<0 || count>4) result.Problem("管理员修复未完成，请按提示重试。");
                    else
                    {
                        result.Changed|=count>0;
                        result.details.Insert(0,count==0?"未发现旧版专线规则。":"已清理并复查 "+count+" 条旧版专线规则。");
                    }
                }
            }
            catch(Win32Exception e)
            {
                result.Problem(e.NativeErrorCode==1223 ? "已取消管理员授权，专线规则尚未检查。" : e.Message);
            }
            return result;
        }
        internal static bool TryCommand(string[] args)
        {
            if(args.Length==0 || (args[0]!=Command && args[0]!=ElevatedCommand)) return false;
            bool quiet=args.Length==2 && args[1]=="--quiet";
            bool machineOnly=args[0]==ElevatedCommand;
            if((args.Length!=1 && !quiet) || ((machineOnly || quiet) && !Elevated))
            {
                Environment.ExitCode=2;
                return true;
            }
            var report=machineOnly || quiet ? Run(true,machineOnly) : Interactive();
            Environment.ExitCode=report.Failed ? 1 : machineOnly && !quiet ? CountBase+report.removed : 0;
            if(!quiet && (!machineOnly || report.Failed))
                MessageBox.Show(report.Message,Title,MessageBoxButtons.OK,report.Failed?MessageBoxIcon.Warning:MessageBoxIcon.Information);
            return true;
        }
    }
}
