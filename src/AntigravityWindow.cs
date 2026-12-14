using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace CodexLink
{
    internal static class AntigravityWindow
    {
        internal static IntPtr Find(ManagedSession job, string profile)
        {
            // Electron's singleton window is named for the exact Chromium user-data directory.
            var window = FindWindowEx(new IntPtr(-3),IntPtr.Zero,"Chrome_MessageWindow",profile);
            int owner;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window,out owner) == 0 ||
                owner != job.RootProcessId || !job.IsRootRunning || !job.ContainsProcess(owner)) return IntPtr.Zero;
            try
            {
                using(var process = Process.GetProcessById(owner))
                    return process.MainWindowHandle == IntPtr.Zero ? IntPtr.Zero : window;
            }
            catch(ArgumentException) { return IntPtr.Zero; }
            catch(InvalidOperationException) { return IntPtr.Zero; }
        }

        internal static bool Deliver(ManagedSession job, string profile, string callback)
        {
            if (String.IsNullOrEmpty(job.WindowExecutable) || !AntigravityCallback.Allowed(callback)) return false;
            var window = Find(job,profile);
            if (window == IntPtr.Zero) return false;
            string program = job.WindowExecutable;
            // Electron accepts the normal singleton launch notification without starting a process.
            string message = "START\0" + Path.GetDirectoryName(program) + "\0\"" + program + "\" \"" + callback + "\"\0";
            var pointer = Marshal.StringToHGlobalUni(message);
            try
            {
                var data = new CopyData { Tag=UIntPtr.Zero, Size=(message.Length+1)*2, Data=pointer };
                UIntPtr reply;
                const uint copyData = 0x004a, bounded = 0x23; // BLOCK | ABORTIFHUNG | ERRORONEXIT
                return SendMessageTimeout(window,copyData,IntPtr.Zero,ref data,bounded,1800,out reply) != IntPtr.Zero &&
                    reply != UIntPtr.Zero && job.IsRootRunning;
            }
            finally { Marshal.FreeHGlobal(pointer); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CopyData { internal UIntPtr Tag; internal int Size; internal IntPtr Data; }
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string className,string title);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern IntPtr SendMessageTimeout(IntPtr window,uint message,IntPtr sender,ref CopyData data,uint flags,uint timeout,out UIntPtr reply);
    }
}
