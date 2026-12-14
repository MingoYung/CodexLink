using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexLink
{
    internal sealed class WallpaperLaunch
    {
        public string Executable { get; private set; }
        public string Bundle { get; private set; }
        public string WorkingDirectory { get; private set; }

        internal WallpaperLaunch(string executable, string bundle, string directory)
        {
            Executable = executable;
            Bundle = bundle;
            WorkingDirectory = directory;
        }

        // Old native launchers place the desktop in two nested kill-on-close jobs.
        // A valid version, a matching bundle or a filename is not proof of exit safety.
        // Add a build only after the foreign-child regression passes on that binary.
        internal static bool SupportsSelectiveExit(Stream runtime)
        {
            using(var sha=System.Security.Cryptography.SHA256.Create())
            {
                string digest=BitConverter.ToString(sha.ComputeHash(runtime)).Replace("-","");
#if WORKFLOW_LAUNCH_TEST
                if(digest==TestRuntimeDigest)return true;
#endif
                return digest=="FD8E952370D0E88BB6E03D87857310F73008C2CC9318DD47B87699CFB729E8E9";
            }
        }

#if WORKFLOW_LAUNCH_TEST
        internal static string TestRuntimeDigest;
#endif
        internal static bool SupportsSelectiveExit(string path)
        {
            using(var image=File.OpenRead(path))return SupportsSelectiveExit(image);
        }

        public static WallpaperLaunch Read(string shortcut)
        {
            var parts = ReadLink(shortcut);
            return FromShortcut(parts.Item1,parts.Item2);
        }

        // Read only. Never ask Explorer to execute or resolve an arbitrary shell target.
        internal static Tuple<string,string> ReadLink(string shortcut)
        {
            if (!IsRegularFile(shortcut) || new FileInfo(shortcut).Length > 131072)
                throw new FileNotFoundException("找不到桌面的 Codex 壁纸快捷方式（Codex.lnk）。请恢复 Code-Codex 的桌面入口。");
            Type type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true);
            object link = Activator.CreateInstance(type);
            try
            {
                ((IPersistFile)link).Load(shortcut, 0);
                var shell = (IShellLinkW)link;
                var path = new StringBuilder(32768);
                var args = new StringBuilder(32768);
                Marshal.ThrowExceptionForHR(shell.GetPath(path, path.Capacity, IntPtr.Zero, 4)); // SLGP_RAWPATH
                Marshal.ThrowExceptionForHR(shell.GetArguments(args, args.Capacity));
                return Tuple.Create(path.ToString(), args.ToString());
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException("无法读取桌面的 Codex 壁纸快捷方式。请检查 Code-Codex 的桌面入口。", ex);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }

        private static WallpaperLaunch FromShortcut(string target, string arguments)
        {
            target = LocalPath(target);
            if (target == null || !Regex.IsMatch(Path.GetFileName(target), @"^CodeCodex(?:-[0-9]+\.[0-9]+\.[0-9]+)?\.exe$", RegexOptions.IgnoreCase)
                || !IsRegularFile(target))
                throw new InvalidOperationException("桌面的 Codex 快捷方式未指向可用的 Code-Codex 壁纸启动器。");

            string[] args = ParseArguments(arguments);
            string bundleArgument = null;
            if (args.Length >= 2 && args[0] == "run")
            {
                if (args.Length == 3 && args[1] == "--ui-bundle") bundleArgument = args[2];
                if (args.Length == 2 && args[1].StartsWith("--ui-bundle=", StringComparison.Ordinal))
                    bundleArgument = args[1].Substring("--ui-bundle=".Length);
            }
            string root = Path.GetDirectoryName(target);
            string integration = Path.Combine(root, "integration");
            string bundle = LocalPath(bundleArgument);
            if (bundle == null || !bundle.StartsWith(integration + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(Path.GetExtension(bundle), ".js", StringComparison.OrdinalIgnoreCase) || !IsRegularFile(bundle))
                throw new InvalidOperationException("桌面的 Codex 快捷方式没有指定可用的壁纸文件。请检查 Code-Codex 的 --ui-bundle 设置。");
            return new WallpaperLaunch(ManagedRuntime(root), bundle, root);
        }

        private static string ManagedRuntime(string root)
        {
            string pointer = Path.Combine(root, "current-version");
            if (!IsRegularFile(pointer) || new FileInfo(pointer).Length > 64)
                throw new InvalidOperationException("无法确认当前 Code-Codex 的安装版本。请检查壁纸启动器的 current-version。");
            string version = File.ReadAllText(pointer, Encoding.UTF8).Trim();
            if (version.Length > 32 || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z"))
                throw new InvalidOperationException("Code-Codex 的安装版本不符合受管启动要求。");

            string versions = Path.Combine(root, "versions");
            string directory = Path.Combine(versions, version);
            string managed = Path.Combine(directory, "code-codex-managed.exe");
            if (!IsRegularFile(managed) || IsRedirected(versions) || IsRedirected(directory))
                throw new FileNotFoundException("找不到 Code-Codex " + version + " 对应的受管启动器 code-codex-managed.exe。请安装此版本的受管组件。", managed);
            return managed;
        }

        public string Arguments(string desktop, string version, string cli, string profile, Uri proxy)
        {
            var args = new List<string> {
                "run", "--managed-session", "--ui-bundle", Quote(Bundle),
                "--codex-exe", Quote(desktop), "--app-server", Quote(cli),
                "--codex-arg", Quote("--user-data-dir=" + profile),
                "--codex-arg", Quote(Route.ElectronProxyArgument(proxy))
            };
            if (!String.IsNullOrEmpty(version)) args.AddRange(new[] { "--codex-version", Quote(version) });
            return String.Join(" ", args);
        }

        // Save a local staging copy. Never resolve or execute either shortcut.
        internal static void CopyWithArguments(string source,string destination,string arguments)
        {
            Type type=Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"),true);
            object link=Activator.CreateInstance(type);
            try
            {
                var file=(IPersistFile)link;
                file.Load(source,0);
                Marshal.ThrowExceptionForHR(((IShellLinkW)link).SetArguments(arguments));
                file.Save(destination,false);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }

        internal static string LocalPath(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            string path = Environment.ExpandEnvironmentVariables(raw);
            if (!Regex.IsMatch(path, @"^[A-Za-z]:[\\/]")) return null;
            try { return Path.GetFullPath(path); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        internal static bool IsRegularFile(string file)
        {
            return File.Exists(file) && !IsRedirected(file);
        }

        internal static bool IsRedirected(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        internal static string Quote(string value)
        {
            // Paths do not contain quotes. Escape both embedded quotes and a
            // trailing separator so argv parsing remains correct for all values.
            return "\"" + Regex.Replace(value, @"(\\*)""|\\+$", m => m.Value.EndsWith("\"")
                ? new string('\\', m.Groups[1].Length * 2 + 1) + "\""
                : m.Value + m.Value) + "\"";
        }

        internal static string[] ParseArguments(string arguments)
        {
            int count;
            IntPtr buffer = CommandLineToArgvW("CodexLink " + arguments, out count);
            if (buffer == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new string[count - 1];
                for (int i = 1; i < count; i++)
                    result[i - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size));
                return result;
            }
            finally { LocalFree(buffer); }
        }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, IntPtr findData, uint flags);
            [PreserveSig] int GetIDList(out IntPtr idList);
            [PreserveSig] int SetIDList(IntPtr idList);
            [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
            [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
            [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
            [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string value);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr handle);
    }
}
