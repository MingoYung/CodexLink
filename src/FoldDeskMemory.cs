using System;
using System.IO;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;

namespace CodexLink
{
    // A single admin-writable machine value is the authority for this Windows user.
    // A scheduled task, a stale process or a copied user profile grants nothing on its own.
    internal static class FoldDeskMemory
    {
        const string Key=@"SOFTWARE\CodexLink\FoldDeskDirect";
        internal static string Sid {get {using(var user=WindowsIdentity.GetCurrent())return user.User.Value;}}
        internal static string Read()
        {
            using(var key=Registry.LocalMachine.OpenSubKey(Key))
                return key==null?null:key.GetValue(Sid,null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        internal static void Store(string value)
        {
            if(value==null)
            {
                using(var key=Registry.LocalMachine.OpenSubKey(Key,true))if(key!=null)key.DeleteValue(Sid,false);
            }
            else using(var key=Registry.LocalMachine.CreateSubKey(Key))key.SetValue(Sid,value,RegistryValueKind.String);
        }
        internal static string Encode(Guid nic,string digest)
        {
            if(nic==Guid.Empty || !FoldDeskRoute.Registered(digest))throw new InvalidDataException("Fold Desk 的网卡或发行校验值无效。");
            return nic.ToString("D")+"|"+digest.ToUpperInvariant();
        }
        internal static Guid Adapter(string value)
        {
            Guid id;
            if(value==null || value.Length!=101 || !Guid.TryParseExact(value.Substring(0,36),"D",out id) ||
                id==Guid.Empty || value[36]!='|' || !FoldDeskRoute.Registered(value.Substring(37)))return Guid.Empty;
            return id;
        }

        // The event is a status indicator. Only the protected registry value, current
        // hardware and release verifier can authorize a filter.
        internal static string StatusName {get {return @"Local\CodexLink.FoldDesk.Active."+Sid;}}
        internal static bool IsPermitted(){return Signaled(StatusName);}
        internal static bool ReleaseChanged(){return Signaled(StatusName+".ReleaseChanged");}
        static bool Signaled(string name)
        {
            try {using(var status=EventWaitHandle.OpenExisting(name))return status.WaitOne(0);}
            catch(WaitHandleCannotBeOpenedException){return false;}
        }
    }
}
