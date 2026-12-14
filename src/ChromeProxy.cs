using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    internal sealed class ChromeProxyPolicy
    {
        internal const int Port = 43879;
        internal const string PolicyPath = @"Software\Policies\Google\Chrome";
        internal const string Endpoint = "socks5://127.0.0.1:43879";
        const string AccountRule = "{\"ProxyMode\":\"fixed_servers\",\"ProxyServer\":\""+Endpoint+"\"}";
        const string GuestRule = "{\"ProxyMode\":\"direct\"}";
        static readonly KeyValuePair<string,object>[] Values = {
            new KeyValuePair<string,object>("WebRtcIPHandling","disable_non_proxied_udp"),
            new KeyValuePair<string,object>("NetworkPredictionOptions",2),
            new KeyValuePair<string,object>("DnsOverHttpsMode","off"),
            new KeyValuePair<string,object>("ProxySettings",AccountRule)
        };
        readonly string state;

        internal ChromeProxyPolicy(string root) { state = Path.Combine(root,"chrome-proxy.enabled"); }
        internal bool Enabled { get { return File.Exists(state); } }
        internal bool Matches(bool account)
        {
            CheckAvailable();
            using (var key = Registry.CurrentUser.OpenSubKey(PolicyPath))
                return Enabled && key != null && Values.All(value=>Object.Equals(key.GetValue(value.Key),
                    value.Key=="ProxySettings" && !account ? GuestRule : value.Value));
        }

        internal void SetRoute(bool account)
        {
            if (Matches(account)) return;
            if (!Matches(!account)) throw new InvalidOperationException("Chrome 的代理保护策略不完整，请核对后再切换。");
            using (var key=Registry.CurrentUser.OpenSubKey(PolicyPath,true))
            {
                key.SetValue("ProxySettings",account ? AccountRule : GuestRule);
                key.Flush();
            }
            if (!Matches(account)) throw new IOException("Chrome 路由策略写入后未通过核对。");
        }

        internal void CheckAvailable()
        {
            foreach (var hive in new[]{RegistryHive.LocalMachine,RegistryHive.CurrentUser})
            foreach (var view in new[]{RegistryView.Registry64,RegistryView.Registry32})
            using (var registry = RegistryKey.OpenBaseKey(hive,view))
            using (var key = registry.OpenSubKey(PolicyPath))
            {
                if (key == null) continue;
                foreach (string name in key.GetValueNames())
                {
                    var owned = Values.FirstOrDefault(value => name.Equals(value.Key,StringComparison.OrdinalIgnoreCase));
                    if (owned.Key == null && !name.StartsWith("Proxy",StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("WebRtcIPHandlingUrl",StringComparison.OrdinalIgnoreCase)) continue;
                    if (OwnedValue(key,name,owned.Value) && hive == RegistryHive.CurrentUser && Enabled) continue;
                    throw new InvalidOperationException("Chrome 已有管理策略 " + name + "。请处理该策略后再启用专线。");
                }
            }
        }

        static bool OwnedValue(RegistryKey key,string name,object value)
        {
            object actual=key.GetValue(name);
            return value != null && (Object.Equals(actual,value) ||
                (name.Equals("ProxySettings",StringComparison.OrdinalIgnoreCase) && Object.Equals(actual,GuestRule)));
        }

        internal void Enable()
        {
            CheckAvailable();
            bool newState = !Enabled;
            if (newState)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(state));
                using (File.Open(state,FileMode.CreateNew,FileAccess.Write,FileShare.Read)) { }
            }
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PolicyPath))
                {
                    foreach (var value in Values)
                    {
                        object existing = key.GetValue(value.Key);
                        if (existing != null && !OwnedValue(key,value.Key,value.Value))
                            throw new InvalidOperationException("Chrome 策略在切换时发生变化，请重试。");
                        if (existing == null) key.SetValue(value.Key,value.Value);
                    }
                    key.Flush();
                }
            }
            catch
            {
                if (newState) Disable();
                throw;
            }
        }

        internal void Disable()
        {
            if (!Enabled) return;
            using (var key = Registry.CurrentUser.OpenSubKey(PolicyPath,true))
            {
                if (key != null)
                {
                    foreach (var value in Values.Reverse())
                        if (OwnedValue(key,value.Key,value.Value)) key.DeleteValue(value.Key,false);
                    key.Flush();
                }
            }
            File.Delete(state);
        }
    }

    internal sealed class ChromeProxy : IDisposable
    {
        internal readonly PreparedLine Line;
        internal readonly Relay Relay;
        volatile ManagedSession account;

        ChromeProxy(PreparedLine line,string chromePath)
        {
            Line = line;
            string sid;
            using (var user = WindowsIdentity.GetCurrent()) sid = user.User.Value;
            int guard;
            using (var self = Process.GetCurrentProcess()) guard = self.Id;
            Relay = new Relay(line.Upstream,pid => pid == guard || IsAccountChrome(pid,chromePath,sid),
                acceptSocks:true,port:ChromeProxyPolicy.Port,probeProcessId:guard);
        }
        internal void BindAccount(ManagedSession browser) { account=browser; }
        bool IsAccountChrome(int pid,string path,string sid)
        {
            var browser=account;
            return browser!=null && browser.ContainsProcess(pid) && IsChrome(pid,path,sid);
        }

internal static async Task<ChromeProxy> Open(Settings settings,string root,CancellationToken token,Upstream shared=null)
        {
            string path = await Task.Run(() => BrowserApp.Chrome.Resolve(),token).ConfigureAwait(false);
            var line = shared==null ? await PreparedLine.Open(settings,root,token).ConfigureAwait(false) : PreparedLine.Borrow(shared);
            try { return new ChromeProxy(line,path); }
            catch { line.Dispose(); throw; }
        }

        [DllImport("kernel32.dll",SetLastError=true)]
        static extern SafeFileHandle OpenProcess(uint access,bool inherit,int pid);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool QueryFullProcessImageName(SafeFileHandle process,int flags,StringBuilder name,ref int length);
        [DllImport("advapi32.dll",SetLastError=true)]
        static extern bool OpenProcessToken(SafeFileHandle process,uint rights,out SafeFileHandle token);

        static bool IsChrome(int pid,string path,string sid)
        {
            if (pid <= 0) return false;
            using (var process = OpenProcess(0x1000,false,pid))
            {
                var name = new StringBuilder(path.Length + 32);
                int length = name.Capacity;
                if (process.IsInvalid || !QueryFullProcessImageName(process,0,name,ref length) ||
                    !String.Equals(name.ToString(),path,StringComparison.OrdinalIgnoreCase))
                    return false;
                SafeFileHandle token;
                if (!OpenProcessToken(process,8,out token)) return false;
                using (token)
                using (var user = new WindowsIdentity(token.DangerousGetHandle()))
                    return user.User != null && user.User.Value == sid;
            }
        }

        public void Dispose() { Relay.Dispose(); Line.Dispose(); }
    }
}
