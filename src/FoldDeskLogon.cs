using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;

namespace CodexLink
{
    internal static class FoldDeskLogon
    {
        static string TaskName {get{return "CodexLink-FoldDesk-"+FoldDeskMemory.Sid;}}
        static string DirectoryPath {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"CodexLink.FoldDesk");}}

        static string Digest(Stream stream)
        {
            using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","");
        }
        static void CheckProtected(string path,bool directory)
        {
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("登录组件目录指向了其他位置。");
            FileSystemSecurity acl=directory?(FileSystemSecurity)Directory.GetAccessControl(path):File.GetAccessControl(path);
            string owner=acl.GetOwner(typeof(SecurityIdentifier)).Value;
            Func<string,bool> trusted=s=>s=="S-1-5-18" || s=="S-1-5-32-544" ||
                s=="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
            if(!trusted(owner))throw new IOException("登录组件目录的所有者不受信任。");
            const FileSystemRights writes=FileSystemRights.Write|FileSystemRights.Delete|FileSystemRights.DeleteSubdirectoriesAndFiles|
                FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership;
            foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))
                if(rule.AccessControlType==AccessControlType.Allow && (rule.PropagationFlags&PropagationFlags.InheritOnly)==0 &&
                    (rule.FileSystemRights&writes)!=0 && !trusted(rule.IdentityReference.Value))
                    throw new IOException("登录组件目录允许普通用户修改，请检查 Program Files 的权限。");
        }
        static string InstallWorker()
        {
            string dir=DirectoryPath;
            CheckProtected(Path.GetDirectoryName(dir),true);
            if(!Directory.Exists(dir))
            {
                var acl=new DirectorySecurity();
                acl.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;GRGX;;;BU)");
                Directory.CreateDirectory(dir,acl);
            }
            CheckProtected(dir,true);
            using(var embedded=typeof(FoldDeskLogon).Assembly.GetManifestResourceStream("FoldDeskDirect.exe"))
            {
                if(embedded==null)throw new IOException("安装包缺少 Fold Desk 登录组件。");
                string hash=Digest(embedded), file=Path.Combine(dir,"Direct-"+hash+".exe");
                if(!File.Exists(file))
                {
                    string temp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
                    try
                    {
                        embedded.Position=0;
                        using(var target=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        {embedded.CopyTo(target);target.Flush(true);}
                        File.Move(temp,file);
                    }
                    finally{if(File.Exists(temp))File.Delete(temp);}
                }
                CheckProtected(file,false);
                using(var image=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
                    if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0 ||
                        !String.Equals(WindowsPath.FromHandle(image.SafeFileHandle),file,StringComparison.OrdinalIgnoreCase) ||
                        Digest(image)!=hash)throw new IOException("登录组件的路径或内容校验失败。");
                return file;
            }
        }
        static dynamic Scheduler()
        {
            dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true));
            service.Connect();return service;
        }
        static dynamic Existing(dynamic folder)
        {
            try{return folder.GetTask(TaskName);}
            catch(Exception ex){if(ex.HResult==unchecked((int)0x80070002) || ex.HResult==unchecked((int)0x80070003))return null;throw;}
        }
        static bool OwnTask(dynamic task)
        {
            if(task==null)return false;
            dynamic actions=task.Definition.Actions;
            if(actions.Count!=1)return false;
            dynamic action=actions.Item(1);
            if(action.Type!=0 || !String.IsNullOrEmpty((string)action.Arguments))return false;
            string file=(string)action.Path;
            string name=Path.GetFileNameWithoutExtension(file);
            return String.Equals(Path.GetDirectoryName(file),DirectoryPath,StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(file).Equals(".exe",StringComparison.OrdinalIgnoreCase) && name.Length==71 &&
                name.StartsWith("Direct-",StringComparison.Ordinal) && name.Substring(7).All(Uri.IsHexDigit);
        }
        static void Locked(Action operation)
        {
            using(var mutex=new Mutex(false,@"Global\CodexLink.FoldDesk.Settings."+FoldDeskMemory.Sid))
            {
                bool held=false;
                try
                {
                    try{held=mutex.WaitOne(4000);}catch(AbandonedMutexException){held=true;}
                    if(!held)throw new IOException("另一窗口正在更改 Fold Desk 许可，请稍后重试。");
                    operation();
                }
                finally{if(held)mutex.ReleaseMutex();}
            }
        }
        internal static void Remember(Guid adapter,string verifiedDigest)
        {
            SaveSelection(adapter,verifiedDigest,true);
        }
        // Deployment can prepare an already chosen home adapter during a remote session.
        // The staged task is not run and the live WFP engine is never opened here.
        internal static void PrepareForLogon(Guid adapter,string digest)
        {
            using(var image=FoldDeskRoute.VerifyPinned(adapter,digest))
                SaveSelection(adapter,image.VerifiedDigest,false);
        }
        static void SaveSelection(Guid adapter,string verifiedDigest,bool startNow)
        {
            if(adapter==Guid.Empty)throw new ArgumentException("请选择物理网卡。");
            Locked(delegate {
                string value=FoldDeskMemory.Encode(adapter,verifiedDigest);
                if(FoldDeskMemory.Read()!=null)throw new IOException("已有记住的设置，请先撤销后再选择网卡。");
                string worker=InstallWorker();
                dynamic service=Scheduler(),folder=service.GetFolder("\\"),old=Existing(folder);
                if(old!=null && !OwnTask(old))throw new IOException("同名登录任务已被其他程序使用。");
                dynamic def=service.NewTask(0);
                def.RegistrationInfo.Description="仅恢复已登记 Fold Desk 主机在所选物理网卡的 UDP 47990 出站许可。";
                string sid=FoldDeskMemory.Sid;
                def.Principal.UserId=sid;def.Principal.LogonType=3;def.Principal.RunLevel=1;
                dynamic trigger=def.Triggers.Create(9);trigger.UserId=sid;
                dynamic settings=def.Settings;
                settings.MultipleInstances=2;settings.ExecutionTimeLimit="PT0S";settings.StartWhenAvailable=true;
                settings.DisallowStartIfOnBatteries=false;settings.StopIfGoingOnBatteries=false;
                settings.RestartCount=3;settings.RestartInterval="PT1M";
                dynamic action=def.Actions.Create(0);action.Path=worker;action.WorkingDirectory=DirectoryPath;
                // Prevent a filtered user token from editing the command of a high-integrity task.
                dynamic registered=folder.RegisterTaskDefinition(TaskName,def,6|16|32,sid,null,3,
                    "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
                try{FoldDeskMemory.Store(value);if(startNow)registered.Run(null);}
                catch{FoldDeskMemory.Store(null);RemoveTask(folder);throw;}
            });
        }
        static void RemoveTask(dynamic folder)
        {
            dynamic task=Existing(folder);
            if(task==null)return;
            if(!OwnTask(task))throw new IOException("检测到同名的其他登录任务，已保留该任务。");
            try{task.Stop(0);}
            catch(Exception ex){if(ex.HResult!=unchecked((int)0x8004130B))throw;}
            folder.DeleteTask(TaskName,0);
        }
        internal static void Forget()
        {
            Locked(delegate {
                // Clear authority first. A stopped, delayed or orphaned task cannot put it back.
                FoldDeskMemory.Store(null);
                RemoveTask(Scheduler().GetFolder("\\"));
            });
        }
        internal static void Resume(string consent)
        {
            if(FoldDeskMemory.Adapter(consent)==Guid.Empty)return;
            Locked(delegate {
                if(FoldDeskMemory.Read()!=consent)return;
                dynamic task=Existing(Scheduler().GetFolder("\\"));
                if(!OwnTask(task))throw new IOException("登录任务缺失，请撤销后重新记住这台电脑。");
                int state=task.State;
                if(state!=4 && state!=2)
                {
                    string expected=InstallWorker();
                    if(!String.Equals((string)task.Definition.Actions.Item(1).Path,expected,StringComparison.OrdinalIgnoreCase))
                        throw new IOException("登录组件已更新，请撤销后重新记住这台电脑。");
                    task.Run(null);
                }
            });
        }
    }
}
