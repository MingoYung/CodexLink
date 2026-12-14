using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal sealed class VaultProviderClient
    {
        internal const string Credential="CodexLink-provider";
        internal const string Operation="VIP16888 固定出口端口维护";
        private const string Portal="https://my.vip16888.com/usercenter/user/mysinglenode.html";
        private static readonly HashSet<string> States=new HashSet<string>(StringComparer.Ordinal) {
            "ready","accepted","changed","uncertain","cooldown","expired","not_found","ambiguous",
            "session_expired","login_rejected","portal_blocked","unavailable"
        };
        readonly ProcessStartInfo isolatedStart;

        internal VaultProviderClient(ProcessStartInfo isolatedStart=null) {this.isolatedStart=isolatedStart;}

        internal async Task<bool> RequestApproval(RecoveryTarget target,CancellationToken token)
        {
            var reply=await VaultRepairClient.InvokeAsync("propose_operation",new {
                name=Credential,route=new {operation=Operation,method="POST",url=Portal,auth="vip16888-session",
                    exit=target.Exit.ToString(),inputs=new[]{"action","exit","port"},
                    outputs=new {state="state",port="port",wait_minutes="wait_minutes",reauthenticated="reauthenticated"}}
            },token,isolatedStart);
            if(reply=="操作已可使用。") return true;
            if(reply.StartsWith("申请已提交。",StringComparison.Ordinal)) return false;
            throw new InvalidDataException("保险库未返回官网授权状态。");
        }

        internal async Task<PortalReply> Execute(RecoveryTarget target,bool rotate,CancellationToken token)
        {
            var reply=await VaultRepairClient.InvokeAsync("use_credential",new {
                name=Credential, operation=Operation,
                arguments=new {action=rotate?"rotate":"inspect",exit=target.Exit.ToString(),port=target.Port}
            },token,isolatedStart);
            Dictionary<string,object> data;
            try { data=new JavaScriptSerializer {MaxJsonLength=1024,RecursionLimit=4}.Deserialize<Dictionary<string,object>>(reply); }
            catch(ArgumentException) {throw new InvalidDataException("保险库未返回有效的官网操作结果。");}
            catch(InvalidOperationException) {throw new InvalidDataException("保险库未返回有效的官网操作结果。");}
            object state,port,minutes,reauth;
            if(data==null || data.Count!=4 || !data.TryGetValue("state",out state) || !data.TryGetValue("port",out port) ||
                !data.TryGetValue("wait_minutes",out minutes) || !data.TryGetValue("reauthenticated",out reauth) ||
                !(state is string) || !States.Contains((string)state) || !(port is int) || (int)port<0 ||
                (int)port>65535 || !(minutes is int) || !(reauth is bool) ||
                ((string)state=="accepted" ? ((int)minutes<1 || (int)minutes>60 || (int)port!=target.Port || !rotate) : (int)minutes!=0) ||
                ((string)state=="ready" && (rotate || (int)port==0)) ||
                ((string)state=="changed" && (!rotate || (int)port==0 || (int)port==target.Port)) ||
                ((string)state=="uncertain" && (!rotate || (int)port!=target.Port)))
                throw new InvalidDataException("保险库未返回有效的官网操作结果。");
            return new PortalReply((string)state,(int)port,(int)minutes,(bool)reauth);
        }
    }
}
