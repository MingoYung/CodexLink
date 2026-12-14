using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace CodexLink
{
    internal static class AntigravityProtocol
    {
        internal const string Switch = "--antigravity-callback";
        internal const string Scheme = "antigravity";
        internal const string CommandKey = @"Software\Classes\antigravity\shell\open\command";
        const RegistryRights ProtectedRights = RegistryRights.SetValue | RegistryRights.Delete;

        internal static string HelperImage { get { return Path.GetFullPath(Assembly.GetExecutingAssembly().Location); } }
        internal static string Command { get { return "\"" + HelperImage + "\" " + Switch + " \"%1\""; } }

        static SecurityIdentifier User()
        {
            using (var owner = WindowsIdentity.GetCurrent()) return owner.User;
        }

        static bool OwnsCommand(RegistryKey key, SecurityIdentifier user)
        {
            return key != null && String.Equals(key.GetValue("") as string,Command,StringComparison.OrdinalIgnoreCase) &&
                key.GetAccessControl(AccessControlSections.Access).GetAccessRules(true,false,typeof(SecurityIdentifier))
                    .Cast<RegistryAccessRule>().Any(rule => rule.IdentityReference.Equals(user) &&
                        rule.AccessControlType == AccessControlType.Deny && (rule.RegistryRights & ProtectedRights) == ProtectedRights);
        }

        internal static bool IsProtected()
        {
            using (var scheme = Registry.CurrentUser.OpenSubKey(ProtocolKey))
            using (var key = Registry.CurrentUser.OpenSubKey(CommandKey))
                return scheme != null && scheme.GetValue("URL Protocol") is string && OwnsCommand(key,User()) &&
                    String.Equals(EffectiveCommand(),Command,StringComparison.OrdinalIgnoreCase);
        }

        const string Classes=@"Software\Classes";
        const string ProtocolKey=Classes+@"\antigravity";
        const string ShellChoice=@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\antigravity";
        const string Conflict="Antigravity 回跳已有其他关联，已保留。请在 Windows「默认应用」中核对 antigravity 协议。";
        const string BadBackup="Antigravity 回跳与原注册记录不一致。已保留原记录，请核对安装路径和协议关联。";

        static bool Exists(RegistryKey hive,string name)
        {
            using(var key=hive.OpenSubKey(name)) return key!=null;
        }

        static string NativeCommand(string path) {return "\""+path+"\" \"%1\"";}

        // Never take over another handler or silently reset a user's explicit default.
        static void RequireVacant()
        {
            if(Exists(Registry.CurrentUser,ProtocolKey) || Exists(Registry.LocalMachine,ProtocolKey) ||
                Exists(Registry.ClassesRoot,Scheme) || Exists(Registry.CurrentUser,ShellChoice) ||
                !String.IsNullOrEmpty(EffectiveCommand())) throw new InvalidOperationException(Conflict);
        }

        static bool HasBackup(string path,string original,string dacl)
        {
            if(!File.Exists(path)) return false;
            var file=new FileInfo(path);
            if(file.Length>65536 || (file.Attributes&FileAttributes.ReparsePoint)!=0) throw new IOException(BadBackup);
            string[] saved=File.ReadAllLines(path,Encoding.UTF8);
            if(saved.Length!=2 || !String.Equals(saved[0],original,StringComparison.OrdinalIgnoreCase) ||
                String.IsNullOrEmpty(saved[1]) || (dacl!=null && saved[1]!=dacl)) throw new IOException(BadBackup);
            return true;
        }

        [DllImport("advapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern int RegRenameKey(Microsoft.Win32.SafeHandles.SafeRegistryHandle parent,string oldName,string newName);

        // Build a complete native registration out of view. RegRenameKey cannot
        // replace an existing destination, including one created during this operation.
        static void RestoreMissing(string image,string original,string backup)
        {
            RequireVacant();
            using(var reader=File.Open(image,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var parent=Registry.CurrentUser.OpenSubKey(Classes,true))
            {
                BrowserApp.Antigravity.VerifyImage(image);
                if(parent==null) throw new IOException("无法读取当前用户的协议注册目录。");
                string pending="CodexLink-AG-"+Guid.NewGuid().ToString("N");
                bool created=false;
                try
                {
                    using(var key=parent.CreateSubKey(pending))
                    {
                        created=true;
                        key.SetValue("","URL:Antigravity",RegistryValueKind.String);
                        using(var command=key.CreateSubKey(@"shell\open\command"))
                        {
                            command.SetValue("",original,RegistryValueKind.String);
                            // A stale backup must be rejected before publishing even a native handler.
                            HasBackup(backup,original,command.GetAccessControl(AccessControlSections.Access)
                                .GetSecurityDescriptorSddlForm(AccessControlSections.Access));
                        }
                        key.SetValue("URL Protocol","",RegistryValueKind.String);
                        key.Flush();
                    }
                    RequireVacant();
                    int result=RegRenameKey(parent.Handle,pending,Scheme);
                    if(result!=0) throw new IOException("未能恢复 Antigravity 回跳，Windows 错误 "+result+"。请重新检查默认应用。");
                    created=false;
                }
                finally { if(created) parent.DeleteSubKeyTree(pending,false); }
            }
            NotifyShell();
        }

        // Auto adaptation repairs only a completely absent native association.
        // Binding the protected session still belongs to an explicit application launch.
        internal static bool EnsureRegistered(string image,string backup)
        {
            if(IsProtected()) return false;
            string original=NativeCommand(image);
            bool saved=HasBackup(backup,original,null);
            bool missing=!Exists(Registry.CurrentUser,ProtocolKey);
            if(missing) RestoreMissing(image,original,backup);
            using(var scheme=Registry.CurrentUser.OpenSubKey(ProtocolKey))
            using(var key=Registry.CurrentUser.OpenSubKey(CommandKey))
            {
                if(scheme==null || !(scheme.GetValue("URL Protocol") is string) || key==null ||
                    !String.Equals(key.GetValue("") as string,original,StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(EffectiveCommand(),original,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(missing ?
                        "Windows 尚未确认 Antigravity 回跳。请重新点「自动适配」。" : Conflict);
                if(saved) HasBackup(backup,original,key.GetAccessControl(AccessControlSections.Access)
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            }
            return missing;
        }

        internal static void Protect(string originalImage, string backup)
        {
            if (IsProtected()) return;
            EnsureRegistered(originalImage,backup);
            var user = User();
            using (var key = Registry.CurrentUser.OpenSubKey(CommandKey,RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ReadKey | RegistryRights.SetValue | RegistryRights.ChangePermissions))
            {
                string original = NativeCommand(originalImage);
                if (key == null || !String.Equals(key.GetValue("") as string,original,StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(EffectiveCommand(),original,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Windows 的 Antigravity 回跳已指向其他处理程序。请先核对协议关联。");
                var acl = key.GetAccessControl(AccessControlSections.Access);
                string previousDacl = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                bool reuse=HasBackup(backup,original,previousDacl);
                if(!reuse)
                {
                    using (var file = new FileStream(backup,FileMode.CreateNew,FileAccess.Write,FileShare.Read))
                    using (var output = new StreamWriter(file,new UTF8Encoding(false)))
                    {
                        output.WriteLine(original); output.WriteLine(previousDacl);
                    }
                }
                try
                {
                    key.SetValue("",Command,RegistryValueKind.String);
                    // Electron re-registers itself on startup. Protect only this one command key.
                    acl.AddAccessRule(new RegistryAccessRule(user,ProtectedRights,AccessControlType.Deny));
                    key.SetAccessControl(acl);
                    key.Flush(); NotifyShell();
                    if (!IsProtected()) throw new IOException("Windows 未启用 Antigravity 回跳保护。");
                }
                catch
                {
                    var restore = new RegistrySecurity();
                    restore.SetSecurityDescriptorSddlForm(previousDacl,AccessControlSections.Access);
                    key.SetAccessControl(restore);
                    key.SetValue("",original,RegistryValueKind.String);
                    key.Flush(); NotifyShell();
                    if(!reuse) File.Delete(backup);
                    throw;
                }
            }
        }

        static string EffectiveCommand()
        {
            uint capacity = 4096;
            var result = new StringBuilder((int)capacity);
            const uint isProtocol = 0x1000, assocCommand = 1;
            return AssocQueryString(isProtocol,assocCommand,Scheme,"open",result,ref capacity) == 0 ? result.ToString() : null;
        }

        static void NotifyShell() { SHChangeNotify(0x08000000,0,IntPtr.Zero,IntPtr.Zero); }

        [DllImport("shlwapi.dll",CharSet=CharSet.Unicode)]
        static extern int AssocQueryString(uint flags,uint query,string association,string extra,StringBuilder output,ref uint length);
        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(uint id,uint flags,IntPtr a,IntPtr b);
    }
}
