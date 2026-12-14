using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CodexLink
{
    internal sealed class Settings
    {
        public string Address = "", Executable = "";
        public string NodeJson = "", NodeName = "", ClashProfileFile = "";
        public bool UseRegularData = true;
        public bool AllowUnproxied;
        public bool HasRoute { get { return NodeJson.Length != 0 || Address.Length != 0; } }
        public string Label
        {
            get
            {
                if (NodeJson.Length != 0) return "独立节点 · " + NodeName;
                if (Address.Length == 0) return "尚未设置";
                return (new Uri(Address).IsLoopback ? "外部代理 · " : "独立代理 · ") + Upstream.Parse(Address).Label;
            }
        }

        static string Protect(string text)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }
        static string Unprotect(string value)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        }
        public static Settings Read(string root, bool useRegularByDefault = true)
        {
            string file = Path.Combine(root, "settings.xml");
            if (!File.Exists(file)) return new Settings { UseRegularData = useRegularByDefault };
            var data = XDocument.Load(file).Root;
            string encrypted = (string)data.Element("route");
            string value = String.IsNullOrEmpty(encrypted) ? "" : Unprotect(encrypted);
            if (value.Length != 0) Upstream.Parse(value);
            var result = new Settings {
                Address = value, Executable = (string)data.Element("executable") ?? "",
                UseRegularData = (bool?)data.Element("useRegularData") ?? useRegularByDefault,
                AllowUnproxied = (bool?)data.Element("allowUnproxied") ?? false
            };
            if(data.Element("node") != null)
            {
                result.NodeJson = Unprotect((string)data.Element("node"));
                result.NodeName = Unprotect((string)data.Element("nodeName"));
                result.ClashProfileFile = (string)data.Element("clashProfile") ?? "";
            }
            return result;
        }
        public void Save(string root)
        {
            if (Address.Length != 0) Upstream.Parse(Address);
            Directory.CreateDirectory(root);
            var doc = new XDocument(new XElement("settings", new XElement("route", Address.Length == 0 ? "" : Protect(Address)),
                new XElement("executable", Executable), new XElement("useRegularData", UseRegularData),
                new XElement("allowUnproxied", AllowUnproxied)));
            if(NodeJson.Length > 0)
            {
                doc.Root.Add(new XElement("node", Protect(NodeJson)),new XElement("nodeName",Protect(NodeName)));
                if (ClashProfileFile.Length != 0) doc.Root.Add(new XElement("clashProfile", ClashProfileFile));
            }
            string file = Path.Combine(root,"settings.xml"), temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                doc.Save(temp);
                if (File.Exists(file)) File.Replace(temp,file,null); else File.Move(temp,file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    // An app adapter owns only the launch contract. Networking and Job lifetime stay shared.
    internal interface IAppTarget
    {
        string Resolve(string selected);
        void CheckExternalInstance(string exe);
        ManagedSession Launch(string exe, string root, Uri endpoint, bool useRegularData);
    }

    internal sealed class DesktopInstanceConflictException : InvalidOperationException
    {
        public DesktopInstanceConflictException(string message) : base(message) { }
    }

    internal sealed class DesktopCodex : IAppTarget
    {
        readonly string wallpaperShortcut;

        public DesktopCodex() : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Codex.lnk")) { }

        internal DesktopCodex(string wallpaperShortcut)
        {
            this.wallpaperShortcut = wallpaperShortcut;
        }

        // Use the Store manifest when a package revision changes its executable name or layout.
        internal static string ManifestDesktop(string packageRoot)
        {
            if(String.IsNullOrEmpty(packageRoot)) return null;
            string manifest = Path.Combine(packageRoot,"AppxManifest.xml");
            if(!File.Exists(manifest)) return null;
            try
            {
                var package = XDocument.Load(manifest).Root;
                var ns = package.Name.Namespace;
                var identity = package.Element(ns + "Identity");
                if(identity == null || !String.Equals((string)identity.Attribute("Name"),"OpenAI.Codex",StringComparison.OrdinalIgnoreCase))
                    return null;
                var applications = package.Element(ns + "Applications");
                if(applications == null) return null;
                string prefix = Path.GetFullPath(packageRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach(var entry in applications.Elements(ns + "Application"))
                {
                    string relative = (string)entry.Attribute("Executable");
                    if(String.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) continue;
                    string path = Path.GetFullPath(Path.Combine(prefix,relative));
                    if(path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) && HasDesktopResources(path)) return path;
                }
            }
            catch(XmlException) {} catch(IOException) {} catch(UnauthorizedAccessException) {} catch(ArgumentException) {}
            return null;
        }
        static bool HasDesktopResources(string file)
        {
            if(String.IsNullOrEmpty(file) || !File.Exists(file) || !String.Equals(Path.GetExtension(file),".exe",StringComparison.OrdinalIgnoreCase)) return false;
            string resources = Path.Combine(Path.GetDirectoryName(file),"resources");
            return File.Exists(Path.Combine(resources,"app.asar")) || Directory.Exists(Path.Combine(resources,"app"));
        }
        public static bool Suitable(string file)
        {
            if(String.IsNullOrEmpty(file) || !Path.IsPathRooted(file) || !HasDesktopResources(file)) return false;
            if(String.Equals(Path.GetFileName(file),"Codex.exe",StringComparison.OrdinalIgnoreCase)) return true;
            return String.Equals(RegisteredEntry(file), file, StringComparison.OrdinalIgnoreCase);
        }

        static string RegisteredEntry(string file)
        {
            string dir = Path.GetDirectoryName(file);
            string candidate = ManifestDesktop(dir) ?? ManifestDesktop(Path.GetDirectoryName(dir));
            return candidate != null && String.Equals(Path.GetDirectoryName(candidate), dir, StringComparison.OrdinalIgnoreCase)
                ? candidate : null;
        }

        static string DesktopVersion(string file)
        {
            string dir = Path.GetDirectoryName(file);
            foreach (string root in new[] { dir, Path.GetDirectoryName(dir) })
            {
                if (!String.Equals(ManifestDesktop(root), file, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var document = XDocument.Load(Path.Combine(root, "AppxManifest.xml")).Root;
                    var identity = document.Element(document.Name.Namespace + "Identity");
                    Version version;
                    if (Version.TryParse((string)identity.Attribute("Version"), out version)) return version.ToString();
                }
                catch (XmlException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }
        public string Resolve(string selected)
        {
            if (!String.IsNullOrWhiteSpace(selected))
            {
                if (Suitable(selected))
                {
                    string file = Path.GetFullPath(selected);
                    // New Store packages include a Codex.exe CLI shim next to
                    // the ChatGPT.exe entry that actually owns the desktop.
                    return RegisteredEntry(file) ?? file;
                }
                string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "WindowsApps","OpenAI.Codex_");
                if (File.Exists(selected) || !selected.StartsWith(store,StringComparison.OrdinalIgnoreCase) ||
                    !System.Text.RegularExpressions.Regex.IsMatch(selected.Substring(store.Length),
                        @"\A[0-9.]+_(x64|arm64)__2p2nqsd0c76g0\\(?:app\\)?(?:ChatGPT|Codex)\.exe\z",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("找不到所选 Codex 桌面程序。请在设置中留空以自动查找，或重新选择桌面程序。");
                // Resolve a vanished Store revision only through Windows' registered package.
            }
            // Query only this user's Codex Store package; filenames vary by package layout.
            var powerShell = Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new ProcessStartInfo(powerShell, "-NoProfile -NonInteractive -Command \"[Console]::OutputEncoding = [Text.Encoding]::UTF8; (Get-AppxPackage -Name OpenAI.Codex -ErrorAction SilentlyContinue).InstallLocation\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            using (var p = Process.Start(psi))
            {
                var read = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(6000)) { try { p.Kill(); p.WaitForExit(1000); } catch {} throw new TimeoutException("Windows 应用查询超时。请在连接设置中选择 Codex.exe。"); }
                foreach (string location in read.GetAwaiter().GetResult().Split(new char[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries))
                {
                    string dir = location.Trim().TrimStart('\uFEFF');
                    if (!Path.IsPathRooted(dir)) continue;
                    string manifestDesktop = ManifestDesktop(dir);
                    if(manifestDesktop != null) return manifestDesktop;
                    foreach (string sub in new string[]{"app", ""})
                    {
                        var file = Path.Combine(dir,sub,"Codex.exe");
                        if (Suitable(file)) return file;
                    }
                }
            }
            throw new FileNotFoundException("未找到 Windows 版 Codex。安装 Codex 桌面版，或在连接设置中选择 Codex.exe。");
        }
        public void CheckExternalInstance(string exe)
        {
            // Never activate a running desktop through its single-instance handler.
            int sessionId; using(var self = Process.GetCurrentProcess()) sessionId = self.SessionId;
            string program = Path.GetFileNameWithoutExtension(exe);
            var standard = new[]{"Codex","ChatGPT"};
            int conflictingPid = 0, unknownPid = 0;
            string conflictingImage = null;
            foreach(string name in standard.Contains(program,StringComparer.OrdinalIgnoreCase) ? standard : new[]{program})
            foreach (var p in Process.GetProcessesByName(name))
            {
                using(p)
                {
                    string image;
                    try
                    {
                        if (p.SessionId != sessionId || p.HasExited) continue;
                        image = p.MainModule.FileName;
                        if (!String.Equals(image,exe,StringComparison.OrdinalIgnoreCase) && !Suitable(image)) continue;
                        if (conflictingPid == 0 || p.MainWindowHandle != IntPtr.Zero)
                        {
                            conflictingPid = p.Id;
                            conflictingImage = image;
                        }
                    }
                    catch (InvalidOperationException) { continue; }
                    catch (System.ComponentModel.Win32Exception) { unknownPid = p.Id; }
                }
            }
            if (conflictingPid != 0)
                throw new DesktopInstanceConflictException("已有外部 Codex 桌面进程（PID " + conflictingPid + "，" + conflictingImage + "）。待它退出后，再从助手启动专用会话。");
            if (unknownPid != 0)
                throw new DesktopInstanceConflictException("无法确认同名进程 PID " + unknownPid + " 的身份。请先核对该进程，再启动专用会话。");
        }
        internal string[] ProtectedLaunchers(string exe,string root,WallpaperLaunch launcher)
        {

            string cli=ModelCheck.FindBundledCli(exe);
            if(cli==null) throw new FileNotFoundException("未找到与 Codex 匹配的 App Server。");
            return launcher==null ? new[]{ScopedCli.Prepare(root),cli} : new[]{launcher.Executable,ScopedCli.Prepare(root),cli};
        }
        public ManagedSession Launch(string exe, string root, Uri endpoint, bool useRegularData = false)
        {
            return LaunchPrepared(exe,root,endpoint,useRegularData,WallpaperLaunch.Read(wallpaperShortcut));
        }

        internal ManagedSession LaunchPrepared(string exe,string root,Uri endpoint,bool useRegularData,WallpaperLaunch launcher)
        {
            string cli = ModelCheck.FindBundledCli(exe);
            if (cli == null) throw new FileNotFoundException("找不到 Codex 安装包附带的 codex.exe。壁纸桥接需要使用同一安装的 App Server。");
            var profile = CodexProfile.Resolve(exe, root, useRegularData);
            CheckExternalInstance(exe); // Repeat after preparing the route, before the launcher can run.
            profile.Prepare();
            string scopedCli = ScopedCli.Prepare(root);
            string args=WallpaperLaunch.Quote("--user-data-dir="+profile.Desktop)+" "+WallpaperLaunch.Quote(Route.ElectronProxyArgument(endpoint));
            var environment = Route.CodexEnvironment(endpoint, profile.Home);
            environment["CODEX_ELECTRON_USER_DATA_PATH"] = profile.Desktop;
            environment["CODEX_CLI_PATH"] = scopedCli;
            environment["CODEXLINK_TARGET_CLI"] = cli;
            if (launcher == null)
                return ManagedSession.Start(exe,args,Path.GetDirectoryName(exe),environment,hiddenConsole:true,windowExecutable:exe);
            // Hold the checked file through CreateProcess, including for legacy callers
            // which did not pass through automatic adaptation.
            using(var locked=File.OpenRead(launcher.Executable))
            {
                if(!WallpaperLaunch.SupportsSelectiveExit(locked))
                    return ManagedSession.Start(exe,args,Path.GetDirectoryName(exe),environment,hiddenConsole:true,windowExecutable:exe);
                args=launcher.Arguments(exe,DesktopVersion(exe),scopedCli,profile.Desktop,endpoint);
                var session=ManagedSession.Start(launcher.Executable,args,launcher.WorkingDirectory,environment,
                    hiddenConsole:true,windowExecutable:exe);
                CodexTaskbar.Queue(session,launcher.WorkingDirectory);
                return session;
            }
        }
    }
}
