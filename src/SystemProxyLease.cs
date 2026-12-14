using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    // The WinINet default LAN connection belongs to the signed-in Windows user.
    internal sealed class LanProxy
    {
        public int Flags {get;set;}
        public string Server {get;set;}
        public string Bypass {get;set;}
        internal static LanProxy Local(int port)
        {
            if(port<1 || port>65535) throw new ArgumentOutOfRangeException("port");
            return new LanProxy {Flags=3,Server="127.0.0.1:"+port.ToString(CultureInfo.InvariantCulture),
                Bypass="localhost;127.0.0.1;[::1]"};
        }
        internal bool Same(LanProxy other)
        {
            return other!=null && Flags==other.Flags && String.Equals(Server??"",other.Server??"",StringComparison.OrdinalIgnoreCase)
                && String.Equals(Bypass??"",other.Bypass??"",StringComparison.OrdinalIgnoreCase);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Option {public int Id;public IntPtr Value;}
        [StructLayout(LayoutKind.Sequential)]
        struct OptionList {public int Size;public IntPtr Connection;public int Count,Error;public IntPtr Options;}
        [DllImport("wininet.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool InternetQueryOptionW(IntPtr handle,int key,ref OptionList list,ref int size);
        [DllImport("wininet.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool InternetSetOptionW(IntPtr handle,int key,ref OptionList list,int size);
        [DllImport("wininet.dll",EntryPoint="InternetSetOptionW",SetLastError=true)]
        static extern bool Notify(IntPtr handle,int key,IntPtr data,int size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr pointer);

        static LanProxy Options(LanProxy setting,int flagsKey)
        {
            // The shipped application and its watchdog are x64. The native union is eight bytes.
            if(IntPtr.Size!=8) throw new PlatformNotSupportedException();
            int stride=Marshal.SizeOf(typeof(Option));
            var memory=Marshal.AllocHGlobal(stride*3);
            IntPtr server=IntPtr.Zero,bypass=IntPtr.Zero;
            bool reading=setting==null;
            try
            {
                if(!reading)
                {
                    server=Marshal.StringToHGlobalUni(setting.Server??"");
                    bypass=Marshal.StringToHGlobalUni(setting.Bypass??"");
                }
                var options=new[]{new Option{Id=flagsKey,Value=reading?IntPtr.Zero:new IntPtr(setting.Flags)},
                    new Option{Id=2,Value=server},new Option{Id=3,Value=bypass}};
                for(int i=0;i<options.Length;i++) Marshal.StructureToPtr(options[i],IntPtr.Add(memory,i*stride),false);
                var list=new OptionList{Size=Marshal.SizeOf(typeof(OptionList)),Count=3,Options=memory};
                int size=list.Size;
                bool ok=reading ? InternetQueryOptionW(IntPtr.Zero,75,ref list,ref size) : InternetSetOptionW(IntPtr.Zero,75,ref list,size);
                int error=ok?0:Marshal.GetLastWin32Error();
                if(reading)
                {
                    for(int i=0;i<options.Length;i++) options[i]=(Option)Marshal.PtrToStructure(IntPtr.Add(memory,i*stride),typeof(Option));
                    server=options[1].Value;bypass=options[2].Value;
                }
                if(!ok) throw new Win32Exception(error);
                if(!reading)
                {
                    Notify(IntPtr.Zero,39,IntPtr.Zero,0);
                    Notify(IntPtr.Zero,37,IntPtr.Zero,0);
                    return setting;
                }
                return new LanProxy {Flags=options[0].Value.ToInt32(),Server=Marshal.PtrToStringUni(server),Bypass=Marshal.PtrToStringUni(bypass)};
            }
            finally
            {
                if(reading){if(server!=IntPtr.Zero) GlobalFree(server);if(bypass!=IntPtr.Zero) GlobalFree(bypass);}
                else {Marshal.FreeHGlobal(server);Marshal.FreeHGlobal(bypass);}
                Marshal.FreeHGlobal(memory);
            }
        }
        internal static LanProxy Read()
        {try{return Options(null,10);}catch(Win32Exception e){if(e.NativeErrorCode!=87) throw;return Options(null,1);}}
        internal void Write(){Options(this,1);}
    }

    internal sealed class SystemProxyLease : IDisposable
    {
        public sealed class Snapshot {public LanProxy Before {get;set;} public int Port {get;set;}}
        readonly Process watcher;
        internal bool Alive
        {
            get {try {return !watcher.HasExited;} catch(InvalidOperationException){return false;}}
        }
        SystemProxyLease(Process watcher){this.watcher=watcher;}
        static string Journal {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodexLink","GlassDesktop","windows-proxy-lease.bin");}}
        static Mutex Owner(){return new Mutex(false,@"Global\CodexLink.WindowsProxy."+WindowsIdentity.GetCurrent().User.Value);}
        static bool Take(Mutex mutex){try{return mutex.WaitOne(0);}catch(AbandonedMutexException){return true;}}
        static void Save(string file,Snapshot state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                byte[] json=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(state));
                File.WriteAllBytes(tmp,ProtectedData.Protect(json,null,DataProtectionScope.CurrentUser));
                File.Move(tmp,file);
            }
            finally{if(File.Exists(tmp)) File.Delete(tmp);}
        }
        internal static void Restore(string file,Func<LanProxy> read,Action<LanProxy> write)
        {
            if(!File.Exists(file)) return;
            if(new FileInfo(file).Length>131072) throw new IOException("系统代理恢复记录过长。");
            byte[] json=ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser);
            var state=new JavaScriptSerializer().Deserialize<Snapshot>(Encoding.UTF8.GetString(json));
            if(state==null || state.Before==null) throw new IOException("系统代理恢复记录无效。");
            if(LanProxy.Local(state.Port).Same(read()))
            {
                write(state.Before);
                if(!state.Before.Same(read())) throw new IOException("Windows 尚未确认恢复原代理。");
            }
            File.Delete(file);
        }
        internal static bool RecoverStale()
        {
            if(!File.Exists(Journal)) return false;
            using(var owner=Owner())
            {
                if(!Take(owner)) throw new IOException("系统代理仍由专线助手接管，请关闭服务后重试。");
                try
                {
                    bool restored=false;
                    Restore(Journal,LanProxy.Read,s=>{s.Write();restored=true;});
                    return restored;
                }
                finally {owner.ReleaseMutex();}
            }
        }
        internal static void Hold(int port,string file,TextReader input,TextWriter output,Func<LanProxy> read,Action<LanProxy> write)
        {
            if(input.ReadLine()!="acquire") return;
            Restore(file,read,write);
            var applied=LanProxy.Local(port);
            Save(file,new Snapshot{Before=read(),Port=port});
            try
            {
                write(applied);
                if(!applied.Same(read())) throw new IOException("Windows 尚未确认系统代理。");
                output.WriteLine("ready");output.Flush();
                input.ReadLine(); // The pipe also closes if the parent process terminates.
            }
            finally{Restore(file,read,write);}
        }
        internal static int RunWatcher(int port)
        {
            if(!Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
            using(var owner=Owner())
            {
                if(!Take(owner)) return 2;
                try {Hold(port,Journal,Console.In,Console.Out,LanProxy.Read,s=>s.Write());return 0;}
                catch(Exception){return 1;}
                finally{owner.ReleaseMutex();}
            }
        }
        internal static async Task<SystemProxyLease> Start(int port,CancellationToken stop)
        {
            var info=new ProcessStartInfo(typeof(SystemProxyLease).Assembly.Location,"--own-system-proxy "+port.ToString(CultureInfo.InvariantCulture))
                {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true};
            var lease=new SystemProxyLease(Process.Start(info));
            try
            {
                lease.watcher.StandardInput.WriteLine("acquire");lease.watcher.StandardInput.Flush();
                var ready=lease.watcher.StandardOutput.ReadLineAsync();
                if(await Task.WhenAny(ready,Task.Delay(10000,stop)).ConfigureAwait(false)!=ready)
                {stop.ThrowIfCancellationRequested();throw new IOException("Windows 系统代理启用超时。");}
                if(await ready.ConfigureAwait(false)!="ready") throw new IOException("Windows 系统代理未启用，请检查是否已有助手正在接管。");
                stop.ThrowIfCancellationRequested();
                return lease;
            }
            catch {lease.Dispose();throw;}
        }
        public void Dispose()
        {
            try
            {
                try {watcher.StandardInput.Close();} catch(IOException) { /* The watcher may have died first. */ }
                if(!watcher.WaitForExit(10000)) throw new IOException("Windows 仍在恢复原代理，请稍后重试离线修复。");
                RecoverStale();
            }
            finally{watcher.Dispose();}
        }
    }
}
