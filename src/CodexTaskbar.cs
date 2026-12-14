
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace CodexLink
{
    internal static class CodexTaskbar
    {
        const string ManagedAppId = "CodexLink.ManagedCodex";
        static readonly Guid AppModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

        internal static void Queue(ManagedSession session, string launcherDirectory)
        {
            Task.Run(async delegate
            {
                try
                {
                    string icon = Path.Combine(launcherDirectory, "Codex-Official.ico");
                    if (!File.Exists(icon)) return;
                    string assistant;
                    using (var self = Process.GetCurrentProcess()) assistant = self.MainModule.FileName;
                    var timer = Stopwatch.StartNew();
                    while (timer.Elapsed < TimeSpan.FromSeconds(45) && session.IsRunning)
                    {
                        foreach (var member in session.Members())
                        {
                            if (!String.Equals(member.Path, session.WindowExecutable, StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                using (var process = Process.GetProcessById(member.ProcessId))
                                {
                                    var window = process.MainWindowHandle;
                                    int pid;
                                    if (window == IntPtr.Zero || GetWindowThreadProcessId(window,out pid)==0 ||
                                        pid!=member.ProcessId || !session.ContainsProcess(pid) ||
                                        !String.Equals(process.MainModule.FileName, member.Path, StringComparison.OrdinalIgnoreCase))
                                        continue;
                                    SetWindowIcon(window, icon, assistant);
                                    return;
                                }
                            }
                            catch (ArgumentException) { }
                            catch (InvalidOperationException) { }
                            catch (Win32Exception) { }
                        }
                        await Task.Delay(320).ConfigureAwait(false);
                    }
                }
                catch (COMException) { }
                catch (IOException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            });
        }

        private static void SetWindowIcon(IntPtr window, string icon, string assistant)
        {
            IPropertyStore store;
            var iid = typeof(IPropertyStore).GUID;
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window,ref iid,out store));
            try
            {
                // Preserve an explicit identity supplied by a newer official app.
                if (HasValue(store,2) || HasValue(store,3) || HasValue(store,4) || HasValue(store,5)) return;
                try
                {
                    Set(store,2,"\"" + assistant + "\"");
                    Set(store,4,"Codex");
                    Set(store,3,icon + ",0");
                    // Notify the taskbar only after the icon and relaunch path are set.
                    Set(store,5,ManagedAppId);
                }
                catch (COMException)
                {
                    Set(store,5,null);
                    Set(store,3,null);
                    Set(store,4,null);
                    Set(store,2,null);
                    throw;
                }
            }
            finally { Marshal.FinalReleaseComObject(store); }
        }

        private static bool HasValue(IPropertyStore store, uint id)
        {
            var key = new PropertyKey { Format=AppModel, Id=id };
            PropertyValue value;
            Marshal.ThrowExceptionForHR(store.GetValue(ref key,out value));
            try { return value.Type!=0; }
            finally { PropVariantClear(ref value); }
        }

        private static void Set(IPropertyStore store, uint id, string text)
        {
            var key = new PropertyKey { Format=AppModel, Id=id };
            var value = text==null ? new PropertyValue() :
                new PropertyValue { Type=31, Text=Marshal.StringToCoTaskMemUni(text) };
            try { Marshal.ThrowExceptionForHR(store.SetValue(ref key,ref value)); }
            finally { PropVariantClear(ref value); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey { internal Guid Format; internal uint Id; }
        [StructLayout(LayoutKind.Explicit,Size=24)]
        private struct PropertyValue
        {
            [FieldOffset(0)] internal ushort Type;
            [FieldOffset(8)] internal IntPtr Text;
        }

        [ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index,out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key,out PropertyValue value);
            [PreserveSig] int SetValue(ref PropertyKey key,ref PropertyValue value);
        }

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr window,ref Guid iid,out IPropertyStore store);
        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropertyValue value);
    }
}
