using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    // Chrome reads UserDataDir before its native process-singleton handoff,
    // including for ordinary shell links and direct launches of chrome.exe.
    internal sealed class ChromeEntryPolicy
    {
        const string Policy = ChromeProxyPolicy.PolicyPath;
        const string RecoveryKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
        const string RecoveryName = "CodexLinkChromeGuest";
        readonly ChromeAccountLayout layout;
        readonly string enabledFile, guest;
        public bool Installed { get { return File.Exists(enabledFile); } }
        public string Guest { get { return guest; } }
        internal string JobName { get { return @"Local\CodexLink.Chrome."+layout.Check(false); } }
        public ChromeEntryPolicy(ChromeAccountLayout layout)
        {
            this.layout = layout;
            enabledFile = Path.Combine(layout.DirectoryPath,"native-entries.enabled");
            guest = Path.Combine(layout.DirectoryPath,"guest");
        }
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
        internal static string DirectoryIdentity(string path)
        {
            path=Path.GetFullPath(path);
            if (!Directory.Exists(path)) return path;
            using(var handle=CreateFile(path,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero))
                return WindowsPath.FromHandle(handle);
        }

        public void Install()
        {
            if (!layout.IsConfigured) throw new IOException("请先配置 Chrome 账号保护卷。");
            using(var key=Registry.CurrentUser.CreateSubKey(Policy))
            {
                if (!Installed && (key.GetValue("UserDataDir")!=null || key.GetValue("BrowserGuestModeEnforced")!=null))
                    throw Conflict();
                CheckPolicies(key);
                Directory.CreateDirectory(guest);
                using (File.Open(enabledFile,FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read)) { }
            }
            RestoreIdleGuest();
        }
        static InvalidOperationException Conflict()
        { return new InvalidOperationException("已有其他 Chrome 档案或访客管理策略。请在 chrome://policy 核对冲突。"); }
        void CheckPolicies(RegistryKey current)
        {
            using(var machine=Registry.LocalMachine.OpenSubKey(Policy))
            {
                if(machine!=null && (machine.GetValue("UserDataDir")!=null || machine.GetValue("BrowserGuestModeEnforced")!=null ||
                    Object.Equals(machine.GetValue("BrowserGuestModeEnabled"),0))) throw Conflict();
            }
            object directory=current.GetValue("UserDataDir"), enforced=current.GetValue("BrowserGuestModeEnforced");
            if ((directory!=null && !Object.Equals(directory,guest) && !Object.Equals(directory,layout.Profile)) ||
                (enforced!=null && !Object.Equals(enforced,1) && !Object.Equals(enforced,0)) ||
                Object.Equals(current.GetValue("BrowserGuestModeEnabled"),0)) throw Conflict();
        }
        internal void LockAccountEntries()
        {
            if (!Installed) return;
            using(var key=Registry.CurrentUser.CreateSubKey(Policy))
            {
                CheckPolicies(key);
                key.SetValue("BrowserGuestModeEnforced",1);
                key.SetValue("UserDataDir",guest);
                key.Flush();
            }
        }
        string RecoveryCommand { get {
            return "\"" + Assembly.GetExecutingAssembly().Location + "\" --restore-chrome-guest \"" +
                Path.GetDirectoryName(layout.DirectoryPath) + "\"";
        } }
        void ArmRecovery()
        {
            using(var recovery=Registry.CurrentUser.CreateSubKey(RecoveryKey))
            {
                object before=recovery.GetValue(RecoveryName);
                if(before!=null && !Object.Equals(before,RecoveryCommand)) throw Conflict();
                recovery.SetValue(RecoveryName,RecoveryCommand);
                recovery.Flush();
            }
        }
        public void StageAccount()
        {
            if (!Installed) throw new IOException("Chrome 的访客入口尚未配置。");
            using(var key=Registry.CurrentUser.CreateSubKey(Policy))
            {
                CheckPolicies(key);
                if (!Object.Equals(key.GetValue("UserDataDir"),guest) || !Object.Equals(key.GetValue("BrowserGuestModeEnforced"),1))
                    throw Conflict();
                // The physical default is still the sealed marker. The guarded
                // root alone gets the explicit vault path while acquiring the singleton.
                key.DeleteValue("UserDataDir");
                key.SetValue("BrowserGuestModeEnforced",0);
                key.Flush();
            }
        }
        public void PublishAccount()
        {
            using(var key=Registry.CurrentUser.CreateSubKey(Policy))
            {
                CheckPolicies(key);
                if (key.GetValue("UserDataDir")!=null || !Object.Equals(key.GetValue("BrowserGuestModeEnforced"),0)) throw Conflict();
                key.SetValue("UserDataDir",layout.Profile); key.Flush();
            }
        }
        public bool Matches(bool account)
        {
            using(var key=Registry.CurrentUser.OpenSubKey(Policy))
                return Installed && key!=null && Object.Equals(key.GetValue("UserDataDir"),account ? layout.Profile : guest)
                    && Object.Equals(key.GetValue("BrowserGuestModeEnforced"),account ? 0 : 1);
        }
        public void Uninstall()
        {
            if (!Installed) return;
            RestoreIdleGuest();
            using(var key=Registry.CurrentUser.OpenSubKey(Policy,true))
            {
                if (!Matches(false)) throw Conflict();
                key.DeleteValue("UserDataDir",false); key.DeleteValue("BrowserGuestModeEnforced",false); key.Flush();
            }
            File.Delete(enabledFile);
        }
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string className,string title);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr window,out int processId);
        internal static int SingletonOwner(string path)
        {
            IntPtr window=FindWindowEx(new IntPtr(-3),IntPtr.Zero,"Chrome_MessageWindow",path);
            int pid;
            return window!=IntPtr.Zero && GetWindowThreadProcessId(window,out pid)!=0 ? pid : 0;
        }
        internal static Process StartHelper(string mode,string root)
        {
            var start=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,mode+" \""+root+"\"") {
                UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
                RedirectStandardInput=true,RedirectStandardOutput=true,StandardOutputEncoding=new UTF8Encoding(false)
            };
            return Process.Start(start);
        }
        internal static void Recover(string root,bool watch,TextReader pipe,TextWriter output)
        {
            var layout=new ChromeAccountLayout(root);
            var entries=new ChromeEntryPolicy(layout);
            if (!entries.Installed) return;
            if (!watch) { entries.RestoreIdleGuest(); return; }
            using (entries.Lease())
            {
                // A foreign descendant may keep a Windows job alive. Never reuse
                // its name for the next account session. Lease serializes recovery.
                int owner;
                if(!Int32.TryParse(pipe.ReadLine(),out owner) || owner<=0)throw new IOException("Chrome 保护会话缺少启动进程。");
                string generation=Guid.NewGuid().ToString("N");
                using (var job=ManagedSession.ReserveBrowserJob(entries.JobName+"."+generation,BrowserApp.Chrome.Resolve()))
                {
                    entries.ArmRecovery();
                    output.WriteLine("ARMED "+generation); output.Flush();
                    job.WatchUntilClose(pipe,entries.LockAccountEntries,owner);
                }
                entries.FinishGuest();
            }
        }

        FileStream Lease()
        {
            return File.Open(Path.Combine(layout.DirectoryPath,"native-entries.lease"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        }
        internal void RestoreIdleGuest()
        {
            using (Lease()) FinishGuest();
        }
        void FinishGuest()
        {
            var deadline=Stopwatch.StartNew();
            string jobName=JobName;
            while (ManagedSession.NamedJobExists(jobName) || SingletonOwner(layout.Profile)!=0 || ChromeProfileDisk.IsAttached(layout.Image))
            {
                if (deadline.ElapsedMilliseconds>=4500) throw new IOException("账号进程组或账号卷仍在使用，访客直连将在账号锁定后恢复。");
                Thread.Sleep(50);
            }
            LockAccountEntries();
            new ChromeProxyPolicy(layout.DirectoryPath).SetRoute(false);
            using(var recover=Registry.CurrentUser.OpenSubKey(RecoveryKey,true))
                if(recover!=null && Object.Equals(recover.GetValue(RecoveryName),RecoveryCommand))
                    recover.DeleteValue(RecoveryName,false);
        }
    }
}
