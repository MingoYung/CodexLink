using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace CodexLink
{
    internal sealed class BrowserApp
    {
        public static readonly BrowserApp Chrome = new BrowserApp("chrome","Chrome","chrome.exe",
            @"Google\Chrome\Application", "Google Chrome");
        public static readonly BrowserApp Antigravity = new BrowserApp("antigravity","Antigravity","Antigravity.exe",
            "Antigravity", "Antigravity", "Google Antigravity", "Google Antigravity App");
        public static readonly BrowserApp[] Managed = { Antigravity };

        // These hashes come from Google-signed Windows installers for releases with unsigned app binaries.
        private const string Antigravity2352Image = "BAA56CFEB0F0934782B60FBA2733313822CFF5F48606D47C5A463A276F2ED138";
        private const string Antigravity2352Asar = "E057115571CF5085406D20F2427A5AFAC272B712EC84332C7157DA0113D4B2D0";
        private const string Antigravity2360Image = "853362AD0B5DE854C917E2B42DE92DA2BA5B65C8389A7EE3CF176B4B2A548859";
        private const string Antigravity2360Asar = "D2BC25EAB00F2FF6F14395E45F13347EEF605AF5A63F28DB7EDBFD2AB42A7571";
        private const string Antigravity2370Image = "924DD2271EF753C736C416B0D33AD3A179F7FC995511FFBF4B658B7DB9258CFB";
        private const string Antigravity2370Asar = "7781B2AA00300902A2A3E2E5F6722EEDC32216C290F426B47B767C7CE8C08E5F";
        readonly string key, executable, installFolder;
        readonly string[] products;
        public readonly string Name;

        private BrowserApp(string key,string name,string executable,string installFolder,params string[] products)
        {
            this.key = key;
            this.executable = executable;
            this.installFolder = installFolder;
            this.products = products;
            Name = name;
        }

        private IEnumerable<string> KnownLocations()
        {
            foreach (var folder in new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            })
                if (Path.IsPathRooted(folder)) yield return Path.Combine(folder,installFolder,executable);

            foreach (var hive in new[]{ RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[]{ RegistryView.Registry64, RegistryView.Registry32 })
            using (var baseKey = RegistryKey.OpenBaseKey(hive,view))
            {
                const string currentVersion = @"Software\Microsoft\Windows\CurrentVersion\";
                using (var appPath = baseKey.OpenSubKey(currentVersion + @"App Paths\" + executable))
                    if (appPath != null) yield return (appPath.GetValue("") as string ?? "").Trim().Trim('"');
                if (this != Antigravity) continue;
                using (var uninstall = baseKey.OpenSubKey(currentVersion + "Uninstall"))
                {
                    if (uninstall == null) continue;
                    foreach (var name in uninstall.GetSubKeyNames())
                    using (var item = uninstall.OpenSubKey(name))
                    {
                        if (item == null) continue;
                        string display = item.GetValue("DisplayName") as string;
                        string version = item.GetValue("DisplayVersion") as string;
                        if (!products.Any(product => String.Equals(display,product,StringComparison.OrdinalIgnoreCase) ||
                            (!String.IsNullOrEmpty(version) && String.Equals(display,product+" "+version,StringComparison.OrdinalIgnoreCase)))) continue;
                        string root = (item.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                        if (Path.IsPathRooted(root)) yield return Path.Combine(root,executable);
                        // Some official installers provide only an absolute DisplayIcon with an optional icon index.
                        string icon = (item.GetValue("DisplayIcon") as string ?? "").Trim();
                        int comma = icon.LastIndexOf(',');
                        int index;
                        if (comma > 0 && Int32.TryParse(icon.Substring(comma+1),out index)) icon = icon.Substring(0,comma);
                        icon = icon.Trim().Trim('"');
                        if (Path.IsPathRooted(icon)) yield return icon;
                    }
                }
            }
        }

        private bool ProductMatches(string path)
        {
            if (!Path.IsPathRooted(path) || !String.Equals(Path.GetFileName(path),executable,StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return false;
            if (!products.Contains(FileVersionInfo.GetVersionInfo(path).ProductName,StringComparer.OrdinalIgnoreCase)) return false;
            return this != Antigravity || File.Exists(Path.Combine(Path.GetDirectoryName(path),"resources","app.asar"));
        }

        public string Locate()
        {
            return KnownLocations().Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(ProductMatches);
        }

        private static string FileHash(string path)
        {
            using (var hash = SHA256.Create())
            using (var file = File.OpenRead(path))
                return BitConverter.ToString(hash.ComputeHash(file)).Replace("-","");
        }

        internal static bool IsKnownAntigravityBundle(string path)
        {
            string imageHash, asarHash;
            switch (FileVersionInfo.GetVersionInfo(path).FileVersion)
            {
                case "2.35.2":
                    imageHash = Antigravity2352Image;
                    asarHash = Antigravity2352Asar;
                    break;
                case "2.36.0":
                    imageHash = Antigravity2360Image;
                    asarHash = Antigravity2360Asar;
                    break;
                case "2.37.0":
                    imageHash = Antigravity2370Image;
                    asarHash = Antigravity2370Asar;
                    break;
                default:
                    return false;
            }

            return FileHash(path) == imageHash &&
                FileHash(Path.Combine(Path.GetDirectoryName(path),"resources","app.asar")) == asarHash;
        }

        internal void VerifyImage(string path)
        {
            if (!ProductMatches(path)) throw new InvalidOperationException("无法确认这是 Google " + Name + " 的桌面程序。");
            if (this == Antigravity && IsKnownAntigravityBundle(path))
                return;
            if (!AuthenticodePublisher.IsValid(path,"Google LLC"))
                throw new InvalidOperationException(Name + " 的程序未通过 Google 发布者校验。请核对官方安装版本。");
        }

        public string Resolve()
        {
            string path = Locate();
            if (path == null)
                throw new FileNotFoundException(this == Antigravity ? "请先安装 Google Antigravity App，然后从助手启动。" : "请先安装 Google Chrome，然后从助手启动。");
            VerifyImage(path);
            return path;
        }

        public ManagedSession Launch(string path,string root,Uri endpoint)
        {
            if (this == Antigravity)
            {
                int desktopSession;
                using (var self = Process.GetCurrentProcess()) desktopSession = self.SessionId;
                var existing = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
                try
                {
                    foreach (var process in existing)
                        if (!process.HasExited && process.SessionId == desktopSession &&
                            String.Equals(process.MainModule.FileName,path,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Antigravity 正在运行（PID " + process.Id + "）。退出后再从助手打开专线窗口。");
                }
                finally { foreach (var process in existing) process.Dispose(); }
            }
            var plan = Arguments(root,endpoint);
            var environment = EnvironmentFor(endpoint);
            if (this == Antigravity)
            {
                environment[MonitorAdapter.ActiveFile]=null;
                if (MonitorAdapter.Installed(path))
                    return StartMonitor(path,root,plan,environment);
                var localized = AntigravityLanguage.TryStart(path,plan,ProfilePath(root),environment);
                if (localized != null) return localized;
            }
            return ManagedSession.Start(path,plan,Path.GetDirectoryName(path),environment,
                hiddenConsole:true,windowExecutable:path);
        }

        private ManagedSession StartMonitor(string path,string root,string plan,Dictionary<string,string> environment)
        {
            string args=MonitorAdapter.Configure(plan,ProfilePath(root),environment);
            var job=ManagedSession.Start(path,args,Path.GetDirectoryName(path),environment,
                hiddenConsole:true,windowExecutable:path);
            job.MonitorRequested=true;
            return job;
        }

        internal string Arguments(string root,Uri endpoint)
        {
            string profile = Directory.CreateDirectory(ProfilePath(root)).FullName;
            return "--user-data-dir=\"" + profile + "\" --proxy-server=socks5://127.0.0.1:" + endpoint.Port +
                " --disable-quic --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
        }

        internal string ProfilePath(string root) { return Path.Combine(root,"apps",key,"profile"); }

        internal Dictionary<string,string> EnvironmentFor(Uri endpoint)
        {
            return Route.BrowserEnvironment(endpoint);
        }
    }

    internal static class AuthenticodePublisher
    {
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
        private struct FileInfo
        {
            internal uint Size;
            [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
            internal IntPtr Handle, KnownSubject;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            internal uint Size;
            internal IntPtr Policy, Client;
            internal uint UIChoice, Revocation, UnionChoice;
            internal IntPtr File;
            internal uint StateAction;
            internal IntPtr State, URL;
            internal uint Flags, UIContext;
            internal IntPtr SignatureSettings;
        }
        [DllImport("wintrust.dll",ExactSpelling=true)]
        private static extern int WinVerifyTrust(IntPtr parent,ref Guid action,ref TrustData trust);

        internal static bool IsValid(string path,string publisher)
        {
            var info = new FileInfo { Size=(uint)Marshal.SizeOf(typeof(FileInfo)), Path=path };
            var address = Marshal.AllocHGlobal((int)info.Size);
            Marshal.StructureToPtr(info,address,false);
            try
            {
                Guid action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                // No trust prompt or network lookup during app launch.
                var trust = new TrustData { Size=(uint)Marshal.SizeOf(typeof(TrustData)), UIChoice=2, UnionChoice=1, File=address, Flags=0x3000 };
                if (WinVerifyTrust(new IntPtr(-1),ref action,ref trust) != 0) return false;
                using (var signedFile = X509Certificate.CreateFromSignedFile(path))
                using (var certificate = new X509Certificate2(signedFile))
                    return certificate.GetNameInfo(X509NameType.SimpleName,false) == publisher;
            }
            catch (CryptographicException) { return false; }
            finally { Marshal.DestroyStructure(address,typeof(FileInfo)); Marshal.FreeHGlobal(address); }
        }
    }
}
