using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    internal static class WindowsPath
    {
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,StringBuilder path,uint size,uint flags);

        internal static string FromHandle(SafeFileHandle handle)
        {
            var path=new StringBuilder(32768);
            uint size=handle.IsInvalid ? 0 : GetFinalPathNameByHandle(handle,path,(uint)path.Capacity,0);
            if(size==0 || size>=path.Capacity) throw new IOException("无法读取 Windows 识别的实际文件路径。");
            string name=path.ToString();
            return name.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase) ? @"\\"+name.Substring(8) :
                name.StartsWith(@"\\?\",StringComparison.Ordinal) ? name.Substring(4) : name;
        }
    }

    public sealed class SessionMember
    {
        public int ProcessId { get; internal set; }
        public string Name { get; internal set; }
        public string Path { get; internal set; }

        public override string ToString() { return Name + "  ·  PID " + ProcessId; }
    }

    // A non-inheritable job per launch. JOB_LIST attaches it at process
    // creation, before the app can run, spawn children or forward activation.
    public sealed class ManagedSession : IDisposable
    {
        private readonly SafeFileHandle job;
        private SafeFileHandle rootHandle;
        private IDisposable launchResource;
        private readonly object gate = new object();
        public int RootProcessId { get; private set; }
        internal bool MonitorRequested { get; set; }
        internal string WindowExecutable { get; private set; }
        public int? RootExitCode
        {
            get
            {
                lock (gate)
                {
                    if (rootHandle == null || rootHandle.IsClosed || Native.WaitForSingleObject(rootHandle, 0) != 0) return null;
                    uint code;
                    return Native.GetExitCodeProcess(rootHandle, out code) ? (int?)unchecked((int)code) : null;
                }
            }
        }
        public bool IsRunning { get { lock(gate) return !job.IsClosed && (IsRootRunning || Members().Length!=0); } }
        internal bool IsRootRunning { get { lock (gate) return rootHandle != null && !rootHandle.IsClosed && Native.WaitForSingleObject(rootHandle,0) == 258; } }

        private ManagedSession(SafeFileHandle handle) { job = handle; }

        public static ManagedSession Start(string executable, string arguments,
            string workingDirectory, IDictionary<string, string> environmentOverrides, bool hiddenConsole = false,
            string windowExecutable = null)
        {
            return Launch(ApplicationJob(),executable,arguments,workingDirectory,environmentOverrides,hiddenConsole,windowExecutable);
        }

        internal static ManagedSession StartWithPipes(string executable,string arguments,string directory,
            IDictionary<string,string> environment,IntPtr readPipe,IntPtr writePipe)
        {
            return Launch(ApplicationJob(),executable,arguments,directory,environment,true,executable,
                new[]{readPipe,writePipe});
        }

        internal void KeepUntilExit(IDisposable resource)
        {
            lock (gate)
            {
                if (job.IsClosed || launchResource != null) throw new InvalidOperationException("进程组无法托管此启动资源。");
                launchResource = resource;
            }
        }

        // Application jobs are a census only. Windows can put the interactive shell
        // and everything it launches into the job, even after our launcher exits.
        // Never enable kill-on-close or terminate a whole application job.
        internal static string NewJobName() { return @"Local\CodexLink.App."+Guid.NewGuid().ToString("N"); }

        static ManagedSession ReserveJob(string name)
        {
            SafeFileHandle handle=Native.CreateJobObject(IntPtr.Zero,name);
            int status=Marshal.GetLastWin32Error();
            if (handle.IsInvalid) throw Native.Error("创建独立进程组");
            if (name!=null && status==183)
            {
                handle.Dispose();
                throw new InvalidOperationException("进程组名称已被占用。");
            }
            return new ManagedSession(handle);
        }

        static ManagedSession ApplicationJob()
        {
            string name=watchApplications ? NewJobName() : null;
            var session=ReserveJob(name);
            session.watchName=name;
            return session;
        }

        internal static ManagedSession ReserveBrowserJob(string name,string image)
        {
            var session=ReserveJob(name);
            try { session.AddImage(image);return session; }
            catch { session.Dispose();throw; }
        }

        // Only the private, hash-verified network core uses kernel auto-exit.
        // SILENT_BREAKAWAY_OK excludes every child from this root-only job.
        internal static ManagedSession StartCore(string image,string arguments,string directory,IDictionary<string,string> environment)
        {
            var session=ReserveJob(null);
            try
            {
                Native.Limits limits=new Native.Limits();
                limits.Basic.LimitFlags=0x1000 | 0x2000;
                if(!Native.SetInformationJobObject(session.job,9,ref limits,Marshal.SizeOf(limits)))
                    throw Native.Error("配置独立网络内核保护");
                return Launch(session,image,arguments,directory,environment,true,null);
            }
            catch { session.Dispose();throw; }
        }

        private static bool watchApplications;
        private string watchName;
        private Process watcher;
        private readonly HashSet<string> images=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly string systemCommand=Path.Combine(Environment.SystemDirectory,"cmd.exe");
        private static readonly string systemDirectory=Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\')+"\\";
        private static readonly HashSet<string> shellImages=new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer.exe","ShellExperienceHost.exe","StartMenuExperienceHost.exe","sihost.exe","dwm.exe",
            "winlogon.exe","csrss.exe","taskhostw.exe","SearchHost.exe","ShellHost.exe","RuntimeBroker.exe",
            "ApplicationFrameHost.exe","TextInputHost.exe","conhost.exe","WindowsTerminal.exe","taskmgr.exe"
        };
        // Tools can use the app proxy while their application is running.
        // Network access alone never authorizes WM_CLOSE or termination.
        private static readonly HashSet<string> relayTools=new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "cmd.exe","pwsh.exe","powershell.exe","node.exe","node_repl.exe","npm.exe","npx.exe",
            "python.exe","python3.exe","pythonw.exe","py.exe","pip.exe","pip3.exe","uv.exe","uvx.exe",
            "curl.exe","git.exe","git-remote-https.exe","git-remote-http.exe","dotnet.exe","go.exe",
            "cargo.exe","codex-computer-use-swift.exe","netease-mail-mcp-server.exe"
        };

        private static bool IsDesktop(string path)
        {
            return String.IsNullOrEmpty(path) || shellImages.Contains(Path.GetFileName(path));
        }

        void AddImage(string image)
        {
            if(String.IsNullOrEmpty(image) || !Path.IsPathRooted(image)) throw new IOException("受管应用路径无效。");
            var path=Path.GetFullPath(image);
            string final;
            using(var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                final=WindowsPath.FromHandle(file.SafeFileHandle);
            foreach(var item in new[]{path,final})
            {
                if(IsDesktop(item) || item.StartsWith(systemDirectory,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("不允许托管 Windows 桌面或系统进程。");
                images.Add(item);
            }
        }

        void IdentifyImages(string image,string window,IDictionary<string,string> environment)
        {
            AddImage(image);
            if(window==null)return;
            if(!images.Contains(window) && File.Exists(window))AddImage(window);
            string cli,wrapper;
            string resources=Path.Combine(Path.GetDirectoryName(window),"resources");
            if(environment!=null && environment.TryGetValue("CODEXLINK_TARGET_CLI",out cli) &&
                environment.TryGetValue("CODEX_CLI_PATH",out wrapper))
            {
                AddImage(cli);
                AddImage(wrapper);
                foreach(var file in new[]{"codex-code-mode-host.exe","codex-command-runner.exe","codex-windows-sandbox-service.exe"})
                {
                    string helper=Path.Combine(resources,file);
                    if(File.Exists(helper))AddImage(helper);
                }
            }
            if(String.Equals(Path.GetFileName(window),"Antigravity.exe",StringComparison.OrdinalIgnoreCase))
            {
                string server=Path.Combine(resources,"bin","language_server.exe");
                if(File.Exists(server))AddImage(server);
            }
        }

        // The helper gets QUERY only, before the job contains any process. The
        // parent end of its pipe is not inheritable. EOF also covers a hard kill.
        private const string WatchMode="--watch-app-exit";
        void ArmWatcher()
        {
            if(watchName==null)return;
            var start=new ProcessStartInfo(typeof(ManagedSession).Assembly.Location,WatchMode) {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,
                StandardOutputEncoding=new UTF8Encoding(false)
            };
            watcher=Process.Start(start);
            var stream=watcher.StandardInput;
            stream.WriteLine(watchName);
            using(var owner=Process.GetCurrentProcess())stream.WriteLine(owner.Id);
            stream.WriteLine(images.Count);
            foreach(var path in images) stream.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
            stream.Flush();
            var ready=watcher.StandardOutput.ReadLineAsync();
            if(!ready.Wait(5000) || ready.Result!="READY" || watcher.HasExited)
                throw new IOException("应用退出看护未就绪，未启动受管应用。");
        }

        internal static bool TryRunWatcher(string[] args)
        {
            watchApplications=true;
            if(args.Length==0 || args[0]!=WatchMode)return false;
            Environment.ExitCode=1;
            try
            {
                if(args.Length!=1 || !Console.IsInputRedirected || !Console.IsOutputRedirected)return true;
                using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))
                using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                {
                    string name=input.ReadLine();
                    const string prefix=@"Local\CodexLink.App.";
                    Guid token;
                    int count,owner;
                    if(name==null || !name.StartsWith(prefix,StringComparison.Ordinal) ||
                       !Guid.TryParseExact(name.Substring(prefix.Length),"N",out token) ||
                       !Int32.TryParse(input.ReadLine(),out owner) || owner<=0 ||
                       !Int32.TryParse(input.ReadLine(),out count) || count<1 || count>32)return true;
                    using(var handle=Native.OpenJobObject(4,false,name))
                    {
                        if(handle.IsInvalid)return true;
                        using(var session=new ManagedSession(handle))
                        {
                            for(int i=0;i<count;i++)
                            {
                                string path=Encoding.UTF8.GetString(Convert.FromBase64String(input.ReadLine()));
                                if(!Path.IsPathRooted(path) || IsDesktop(path) ||
                                    path.StartsWith(systemDirectory,StringComparison.OrdinalIgnoreCase))return true;
                                session.images.Add(path);
                            }
                            if(session.ReadIds().Length!=0)return true;
                            output.WriteLine("READY");output.Flush();
                            session.WatchUntilClose(input,null,owner);
                        }
                    }
                }
                Environment.ExitCode=0;
            }
            catch(Exception) { Environment.ExitCode=1; }
            return true;
        }

        internal void WatchUntilClose(TextReader pipe,Action lockEntries=null,int owner=0)
        {
            launcherPid=owner;
            try
            {
                int pid;
                if(Int32.TryParse(pipe.ReadLine(),out pid) && pid>0)
                {
                    RootProcessId=pid;
                    pipe.ReadLine();
                }
            }
            catch(IOException) { }
            finally
            {
                try { if(lockEntries!=null)lockEntries(); }
                finally
                {
                    string detail;
                    if(!TryStop(0,3500,out detail))throw new IOException(detail);
                }
            }
        }

        internal static bool NamedJobExists(string name)
        {
            using(var handle=Native.OpenJobObject(4,false,name)) // JOB_OBJECT_QUERY
            {
                if (!handle.IsInvalid) return true;
                if (Marshal.GetLastWin32Error()==2) return false;
                throw Native.Error("核对账号进程组");
            }
        }

        internal static ManagedSession StartGuarded(string jobName,string executable,string arguments)
        {
            // The recovery worker owns the other handle and can drain this exact job on pipe loss.
            var handle=Native.OpenJobObject(1|4,false,jobName); // ASSIGN_PROCESS | QUERY
            if (handle.IsInvalid) throw Native.Error("打开账号保护进程组");
            return Launch(new ManagedSession(handle),executable,arguments,System.IO.Path.GetDirectoryName(executable),null,true,executable);
        }

        static ManagedSession Launch(ManagedSession session,string executable,string arguments,string directory,
            IDictionary<string,string> environmentOverrides,bool hiddenConsole,string windowExecutable,IntPtr[] pipes=null)
        {
            try
            {
                if (!System.IO.Path.IsPathRooted(executable) || !File.Exists(executable))
                    throw new FileNotFoundException("找不到应用的可执行文件。", executable);
                if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("启动目录不存在。");
                session.IdentifyImages(executable,windowExecutable,environmentOverrides);
                session.WindowExecutable=windowExecutable;
                // The watcher's redirected stdio must not keep a browser control
                // pipe open after the browser itself has exited.
                if(pipes!=null && session.watchName!=null)
                    foreach(IntPtr pipe in pipes)
                        if(!Native.SetHandleInformation(pipe,1,0))throw Native.Error("隔离浏览器管道");
                session.ArmWatcher();
                if(pipes!=null && session.watchName!=null)
                    foreach(IntPtr pipe in pipes)
                        if(!Native.SetHandleInformation(pipe,1,1))throw Native.Error("准备浏览器管道");
                session.RootProcessId=session.CreateMember(executable,arguments,directory,BuildEnvironment(environmentOverrides),hiddenConsole,pipes);
                if(session.watcher!=null)
                {
                    session.watcher.StandardInput.WriteLine(session.RootProcessId);
                    session.watcher.StandardInput.Flush();
                    if(session.watcher.HasExited)throw new IOException("应用退出看护已中断。");
                }
                return session;
            }
            catch { session.Dispose(); throw; }
        }

        private static string BuildEnvironment(IDictionary<string,string> overrides)
        {
            var values = new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
                values[(string)item.Key] = (string)item.Value;
            if (overrides != null)
                foreach (var item in overrides)
                {
                    if (String.IsNullOrEmpty(item.Key) || item.Key.IndexOfAny(new[] { '=', '\0' }) >= 0 ||
                        (item.Value != null && item.Value.IndexOf('\0') >= 0))
                        throw new ArgumentException("应用环境变量含有无效字符。");
                    if (item.Value == null) values.Remove(item.Key);
                    else values[item.Key] = item.Value;
                }
            var block = new StringBuilder();
            foreach (var item in values) block.Append(item.Key).Append('=').Append(item.Value).Append('\0');
            return block.Append('\0').ToString();
        }

        private int CreateMember(string executable, string arguments, string directory, string environment, bool hiddenConsole, IntPtr[] pipes)
        {
            int attributes=pipes==null?1:2;
            IntPtr size = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, attributes, 0, ref size);
            if (size == IntPtr.Zero) throw Native.Error("计算启动参数大小");
            var startup = new Native.StartupInfoEx();
            startup.Info.cb = Marshal.SizeOf(startup);
            IntPtr list = IntPtr.Zero, value = IntPtr.Zero, block = IntPtr.Zero, handles=IntPtr.Zero, descriptors=IntPtr.Zero;
            bool initialized = false;
            try
            {
                list = Marshal.AllocHGlobal(size);
                initialized = Native.InitializeProcThreadAttributeList(list, attributes, 0, ref size);
                if (!initialized) throw Native.Error("初始化启动参数");
                value = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(value, job.DangerousGetHandle());
                // ProcThreadAttributeJobList | PROC_THREAD_ATTRIBUTE_INPUT
                if (!Native.UpdateProcThreadAttribute(list, 0, new IntPtr(0x2000D), value,
                    new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero)) throw Native.Error("绑定专属进程组");
                if(pipes!=null)
                {
                    // Only these two child endpoints are inheritable. Chromium reads CRT fd 3 and writes fd 4.
                    handles=Marshal.AllocHGlobal(2*IntPtr.Size);
                    for(int i=0;i<2;i++) Marshal.WriteIntPtr(handles,i*IntPtr.Size,pipes[i]);
                    if(!Native.UpdateProcThreadAttribute(list,0,new IntPtr(0x20002),handles,
                        new IntPtr(2*IntPtr.Size),IntPtr.Zero,IntPtr.Zero)) throw Native.Error("绑定浏览器专用管道");
                    byte[] table=new byte[4+5+5*IntPtr.Size];
                    table[0]=5;
                    for(int i=0;i<5;i++)
                    {
                        table[4+i]=(byte)(i<3?0:9);
                        long handle=i<3?-1:pipes[i-3].ToInt64();
                        Buffer.BlockCopy(BitConverter.GetBytes(handle),0,table,9+i*IntPtr.Size,IntPtr.Size);
                    }
                    descriptors=Marshal.AllocHGlobal(table.Length);
                    Marshal.Copy(table,0,descriptors,table.Length);
                    startup.Info.ReservedCount=(short)table.Length;
                    startup.Info.ReservedPtr=descriptors;
                }
                startup.Attributes = list;
                block = Marshal.StringToHGlobalUni(environment);
                var command = new StringBuilder("\"" + executable + "\" " + (arguments ?? ""));
                Native.ProcessInfo process;
                int flags = 0x80000 | 0x400; // EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT
                if (hiddenConsole) flags |= 0x08000000; // CREATE_NO_WINDOW for a console-only probe
                if (!Native.CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, pipes!=null,
                    flags, block, directory, ref startup, out process))
                    throw Native.Error("启动独立应用实例");
                Native.CloseHandle(process.Thread);
                rootHandle = new SafeFileHandle(process.Process, true);
                return process.ProcessId;
            }
            finally
            {
                if (initialized) Native.DeleteProcThreadAttributeList(list);
                if(descriptors!=IntPtr.Zero) Marshal.FreeHGlobal(descriptors);
                if(handles!=IntPtr.Zero) Marshal.FreeHGlobal(handles);
                if (block != IntPtr.Zero) Marshal.FreeHGlobal(block);
                if (value != IntPtr.Zero) Marshal.FreeHGlobal(value);
                if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
                GC.KeepAlive(job);
            }
        }

        // Kernel job membership rather than a system-wide process name match.
        private int[] ReadIds()
        {
            if (job.IsClosed) return new int[0];
            for (int count = 16; count <= 1048576; count *= 2)
            {
                int size = 8 + IntPtr.Size * count;
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!Native.QueryInformationJobObject(job, 3, buffer, size, IntPtr.Zero))
                    {
                        if (Marshal.GetLastWin32Error() == 234) continue; // ERROR_MORE_DATA
                        throw Native.Error("读取受管进程");
                    }
                    int total = Marshal.ReadInt32(buffer, 0), used = Marshal.ReadInt32(buffer, 4);
                    if (total > used || used > count) continue;
                    var ids = new int[used];
                    for (int i = 0; i < used; ++i) ids[i] = (int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size);
                    return ids;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            throw new InvalidOperationException("进程组成员数持续变化，请重试。");
        }

        private static string ImagePath(SafeFileHandle process)
        {
            int length=512;
            var image=new StringBuilder(length);
            if(Native.QueryFullProcessImageName(process,0,image,ref length))return image.ToString();
            if(Marshal.GetLastWin32Error()!=122)return null;
            length=32768;
            image=new StringBuilder(length);
            return Native.QueryFullProcessImageName(process,0,image,ref length) ? image.ToString() : null;
        }

        private bool LiveMember(SafeFileHandle process)
        {
            bool member;
            return !process.IsInvalid && Native.WaitForSingleObject(process,0)==258 &&
                Native.IsProcessInJob(process,job,out member) && member;
        }

        // Check a live parent chain as well as the image. A user may have opened
        // another instance of the same application from an inherited Explorer.
        // Launcher processes can exit normally before their windows appear.
        int launcherPid;
        readonly System.Collections.Concurrent.ConcurrentDictionary<int,long> knownParents=
            new System.Collections.Concurrent.ConcurrentDictionary<int,long>();

        private bool AppBranch(SafeFileHandle process,int id,bool relay,int depth)
        {
            if(depth>=48)return false;
            if(id==RootProcessId)return true;
            Native.BasicProcess info;
            if(Native.NtQueryInformationProcess(process,0,out info,Marshal.SizeOf(typeof(Native.BasicProcess)),IntPtr.Zero)!=0)
                return false;
            int parent=(int)info.Parent;
            if(parent<=0 || parent==id)return false;
            if(parent==RootProcessId || (RootProcessId==0 && parent==launcherPid))return true;
            using(var ancestor=Native.OpenProcess(0x101000,false,parent))
            {
                long born,older,exit,kernel,user;
                if(!Native.GetProcessTimes(process,out born,out exit,out kernel,out user))return false;
                // No parent identity, no authority. Keep a previous positive
                // observation of THIS child, never trust an orphan by PID alone.
                if(ancestor.IsInvalid || Native.WaitForSingleObject(ancestor,0)==0)
                    return knownParents.TryGetValue(id,out older) && older==born;
                if(!Native.GetProcessTimes(ancestor,out older,out exit,out kernel,out user) ||
                    older>born || !LiveMember(ancestor))return false;
                string path=ImagePath(ancestor);
                if(IsDesktop(path))return false;
                bool command=String.Equals(path,systemCommand,StringComparison.OrdinalIgnoreCase);
                if(!(images.Contains(path) || command || (relay && relayTools.Contains(Path.GetFileName(path)))))return false;
                if(!AppBranch(ancestor,parent,relay,depth+1))return false;
                if(!relay)knownParents[id]=born;
                return true;
            }
        }

        private static bool OwnsDesktop(int pid)
        {
            int desktop,taskbar;
            return (Native.GetWindowThreadProcessId(Native.GetShellWindow(),out desktop)!=0 && pid==desktop) ||
                (Native.GetWindowThreadProcessId(Native.FindWindow("Shell_TrayWnd",null),out taskbar)!=0 && pid==taskbar);
        }

        private string Identify(SafeFileHandle process,int pid,bool relay)
        {
            if(!LiveMember(process))return null;
            string path=ImagePath(process);
            if(IsDesktop(path))return null;
            if(!images.Contains(path) && !(relay && relayTools.Contains(Path.GetFileName(path))))return null;
            return AppBranch(process,pid,relay,0) ? path : null;
        }

        public SessionMember[] Members()
        {
            lock(gate)
            {
                var members=new List<SessionMember>();
                foreach(int id in ReadIds())
                using(var process=Native.OpenProcess(0x101000,false,id))
                {
                    string path=Identify(process,id,false);
                    if(path!=null) members.Add(new SessionMember { ProcessId=id,Path=path,Name=Path.GetFileName(path) });
                }
                return members.ToArray();
            }
        }

        public bool ContainsProcess(int pid)
        {
            // No gate here: closing applications can still need the relay to save.
            if(pid<=0 || job.IsClosed)return false;
            try
            {
                using(var process=Native.OpenProcess(0x101000,false,pid))
                    return Identify(process,pid,true)!=null;
            }
            catch(ObjectDisposedException) { return false; }
        }

        // This stage allows save prompts and does not force termination.
        public bool TryCloseGracefully(int milliseconds, out string detail)
        {
            lock (gate)
            {
                var ids = new HashSet<int>(Members().Select(m=>m.ProcessId));
                if(ids.Count==0)
                {
                    if(IsRootRunning){detail="无法确认应用身份，未发送关闭消息。";return false;}
                    detail="受管进程已全部结束。";return true;
                }
                Native.EnumWindows(delegate(IntPtr window, IntPtr unused) {
                    int id;
                    Native.GetWindowThreadProcessId(window, out id);
                    if (!ids.Contains(id) || (WindowExecutable == null && id != RootProcessId) || !Native.IsWindowVisible(window))
                        return true;
                    IntPtr owner = Native.GetWindow(window, 4); // GW_OWNER: keep visible owned dialogs open.
                    if (owner != IntPtr.Zero && (WindowExecutable == null || Native.IsWindowVisible(owner))) return true;
                    using (var process = Native.OpenProcess(0x101000, false, id))
                    {
                        string path=Identify(process,id,false);
                        int current;
                        if (path!=null && !OwnsDesktop(id) && (WindowExecutable==null || String.Equals(path,WindowExecutable,StringComparison.OrdinalIgnoreCase)) &&
                            Native.GetWindowThreadProcessId(window,out current)!=0 && current==id)
                            Native.PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero);
                    }
                    return true;
                }, IntPtr.Zero);
                if (WaitForEmpty(milliseconds)) { detail = "受管进程已全部结束。"; return true; }
                detail = "等待受管进程关闭。请检查是否有保存提示或仍在运行的任务。\n" +
                    String.Join("\n", Members().Select(DescribeForExit).ToArray());
                return false;
            }
        }

        // Never terminate a tree. Pin and verify the exact same kernel handle
        // used for termination, including when a PID is recycled mid-shutdown.
        public bool TryStop(int gracefulMs,int forcedMs,out string detail)
        {
            lock(gate)
            {
                if(gracefulMs>0 && TryCloseGracefully(gracefulMs,out detail))return true;
                var timer=Stopwatch.StartNew();
                do
                {
                    var owned=Members();
                    if(owned.Length==0)
                    {
                        // Windows can remove an exiting process from the job
                        // before its original process handle becomes signalled.
                        // Wait only on that handle, within the original deadline.
                        // A missing identity never grants authority to terminate.
                        if(!IsRootRunning){detail="受管进程已全部结束。";return true;}
                        int remaining=forcedMs-(int)timer.ElapsedMilliseconds;
                        if(remaining<=0)break;
                        Native.WaitForSingleObject(rootHandle,(uint)Math.Min(40,remaining));
                        continue;
                    }
                    foreach(var member in owned)
                    using(var process=Native.OpenProcess(0x101001,false,member.ProcessId))
                    {
                        if(Identify(process,member.ProcessId,false)!=null && !OwnsDesktop(member.ProcessId))
                            Native.TerminateProcess(process,1);
                    }
                    if(WaitForEmpty(Math.Min(100,Math.Max(0,forcedMs-(int)timer.ElapsedMilliseconds))))
                    {detail="受管进程已全部结束。";return true;}
                } while(timer.ElapsedMilliseconds<forcedMs);
                var last=Members();
                if(last.Length==0)
                {
                    if(IsRootRunning){detail="无法再次核实应用身份，已保留该进程。";return false;}
                    detail="受管进程已全部结束。";return true;
                }
                detail="Windows 正在结束以下进程，退出尚未完成。\n"+
                    String.Join("\n",last.Select(DescribeForExit).ToArray());
                return false;
            }
        }

        private bool WaitForEmpty(int milliseconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (IsRunning)
            {
                int remaining = Math.Max(0, milliseconds) - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0) return false;
                Thread.Sleep(Math.Min(40, remaining));
            }
            return true;
        }

        private static string DescribeForExit(SessionMember member)
        {
            return member.ToString() + (String.IsNullOrEmpty(member.Path) ? "" : "    " + member.Path);
        }

        public void Dispose()
        {
            IDisposable resource;
            lock (gate)
            {
                if(job.IsClosed)return;
                try
                {
                    if(rootHandle!=null)
                    {
                        string detail;
                        TryStop(0,600,out detail);
                    }
                }
                catch(Win32Exception) { /* The watcher independently rechecks ownership. */ }
                finally
                {
                    job.Dispose();
                    if(rootHandle!=null)rootHandle.Dispose();
                    if(watcher!=null)
                    {
                        try { watcher.StandardInput.Close(); } catch(IOException) { }
                        watcher.Dispose();
                        watcher=null;
                    }
                    resource=launchResource;
                    launchResource=null;
                }
            }
            if (resource != null) resource.Dispose();
        }

        private static class Native
        {
            internal static Exception Error(string operation)
            {
                int code = Marshal.GetLastWin32Error();
                return new Win32Exception(code, operation + "失败（" + code + "）：" + new Win32Exception(code).Message);
            }
            [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
            {
                internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
                internal uint LimitFlags;
                internal UIntPtr MinWorkingSet, MaxWorkingSet;
                internal uint ActiveProcessLimit;
                internal UIntPtr Affinity;
                internal uint PriorityClass, SchedulingClass;
            }
            [StructLayout(LayoutKind.Sequential)] internal struct Limits
            {
                internal BasicLimits Basic;
                internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
                internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
            }
            [StructLayout(LayoutKind.Sequential)] internal struct StartupInfo
            {
                internal int cb;
                internal IntPtr Reserved, Desktop, Title;
                internal int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
                internal short Show, ReservedCount;
                internal IntPtr ReservedPtr, StdIn, StdOut, StdErr;
            }
            [StructLayout(LayoutKind.Sequential)] internal struct StartupInfoEx
            { internal StartupInfo Info; internal IntPtr Attributes; }
            [StructLayout(LayoutKind.Sequential)] internal struct ProcessInfo
            { internal IntPtr Process, Thread; internal int ProcessId, ThreadId; }
            internal delegate bool WindowCallback(IntPtr window, IntPtr data);
            [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
            internal static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
            [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
            internal static extern SafeFileHandle OpenJobObject(uint access,bool inherit,string name);
            [DllImport("kernel32.dll", SetLastError=true)]
            internal static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
            [DllImport("kernel32.dll", SetLastError=true)]
            internal static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, IntPtr data, int size, IntPtr returned);
            [DllImport("kernel32.dll", SetLastError=true)]
            internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
            [DllImport("kernel32.dll", SetLastError=true)]
            internal static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute,
                IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
            [DllImport("kernel32.dll")] internal static extern void DeleteProcThreadAttributeList(IntPtr list);
            [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)]
            internal static extern bool CreateProcessW(string app, StringBuilder command, IntPtr processSecurity,
                IntPtr threadSecurity, bool inheritHandles, int flags, IntPtr environment, string directory,
                ref StartupInfoEx startup, out ProcessInfo process);
            [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetHandleInformation(IntPtr handle,uint mask,uint flags);
            [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr handle);
            [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(SafeFileHandle handle, uint ms);
            [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(SafeFileHandle handle, out uint exitCode);
            [StructLayout(LayoutKind.Sequential)] internal struct BasicProcess
            { internal IntPtr Reserved, Peb, Reserved2, Reserved3, Id, Parent; }
            [DllImport("ntdll.dll")] internal static extern int NtQueryInformationProcess(SafeFileHandle process,int kind,out BasicProcess info,int size,IntPtr returned);
            [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(SafeFileHandle process,out long creation,out long exit,out long kernel,out long user);
            [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool TerminateProcess(SafeFileHandle process,uint exitCode);
            [DllImport("kernel32.dll", SetLastError=true)] internal static extern SafeFileHandle OpenProcess(uint access, bool inherit, int id);
            [DllImport("kernel32.dll", SetLastError=true)]
            internal static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
            [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern bool QueryFullProcessImageName(
                SafeFileHandle process, int flags, StringBuilder image, ref int size);
            [DllImport("user32.dll")] internal static extern IntPtr GetShellWindow();
            [DllImport("user32.dll",CharSet=CharSet.Unicode)] internal static extern IntPtr FindWindow(string className,string title);
            [DllImport("user32.dll")] internal static extern bool EnumWindows(WindowCallback callback, IntPtr argument);
            [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
            [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
            [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr window, uint command);
            [DllImport("user32.dll", CharSet=CharSet.Unicode)] internal static extern bool PostMessage(IntPtr window, uint message, IntPtr wp, IntPtr lp);
        }
    }
}
