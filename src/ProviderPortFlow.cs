using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal static class ProviderPortFlow
    {
        internal static async Task<PortalReply> Visit(PortRecovery recovery,RecoveryTarget target,bool submitted,
            Func<bool,CancellationToken,Task<PortalReply>> call,Func<CancellationToken,Task<bool>> stillDown,
            Action reserve,CancellationToken token)
        {
            var page=await call(false,token);
            if(page.State!="ready") return page;
            if(submitted)
            {
                if(page.Port==recovery.OldPort) return new PortalReply("reconciling");
                recovery.Confirm(target.Key,10);
                return new PortalReply("observed",page.Port,10);
            }
            if(page.Port!=target.Port)
            {
                reserve();
                recovery.Confirm(target.Key,10);
                return new PortalReply("observed",page.Port,10);
            }
            if(!await stillDown(token)) return new PortalReply("recovered");
            token.ThrowIfCancellationRequested();
            reserve();
            var result=await call(true,token);
            if(result.State=="accepted" || result.State=="changed")
                recovery.Confirm(target.Key,result.State=="accepted"?result.Minutes:10);
            else if(result.State!="uncertain")
                recovery.BeforeSendRejected(target.Key,result.State=="cooldown");
            return result;
        }
    }
}
