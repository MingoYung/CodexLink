using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    // A link is evidence of the user's choice, never an executable command.
    internal static class AdapterFiles
    {
        internal static bool DirectoryOk(string path)
        { return Directory.Exists(path) && !WallpaperLaunch.IsRedirected(path); }

        internal static bool FileOk(string path,long max)
        {
            if (!WallpaperLaunch.IsRegularFile(path)) return false;
            var size = new FileInfo(path).Length;
            return size>0 && size<=max;
        }

        internal static bool Same(string a,string b)
        { return a!=null && b!=null && String.Equals(a,b,StringComparison.OrdinalIgnoreCase); }

        internal static bool Version(string s)
        { return s!=null && Regex.IsMatch(s,@"\A[0-9]{1,8}\.[0-9]{1,8}\.[0-9]{1,8}\z"); }

        internal static Dictionary<string,object> Manifest(string path)
        {
            if (!FileOk(path,65536)) return null;
            return new JavaScriptSerializer {MaxJsonLength=65536,RecursionLimit=12}
                .Deserialize<Dictionary<string,object>>(File.ReadAllText(path,Encoding.UTF8));
        }

        internal static string Field(Dictionary<string,object> data,string key)
        { object x; return data!=null && data.TryGetValue(key,out x) ? x as string : null; }

        internal static string Hash(Stream stream)
        { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-",""); }

        internal static string Hash(string path)
        { using(var stream=File.OpenRead(path)) return Hash(stream); }

        internal static IEnumerable<string> Shortcuts(params string[] names)
        {
            foreach (var location in new[]{Environment.SpecialFolder.DesktopDirectory,Environment.SpecialFolder.Programs})
            {
                string folder=Environment.GetFolderPath(location);
                if (!Path.IsPathRooted(folder) || folder.StartsWith(@"\\") || !DirectoryOk(folder)) continue;
                foreach(string name in names)
                {
                    string file=Path.Combine(folder,name+".lnk");
                    if(File.Exists(file)) yield return file;
                }
            }
        }
    }

    internal static class MonitorAdapter
    {
        internal const string ActiveFile="AGY_BROWSER_ACTIVE_PORT_FILE";
        const string Plugin="antigravity-context-monitor";
        internal const string CdpArgument="--remote-debugging-port=0";

        internal static bool Installed(string verifiedImage)
        {
            try
            {
                string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!Path.IsPathRooted(home) || home.StartsWith(@"\\")) return false;
                var path=Path.Combine(home,".gemini","config","plugins",Plugin);
                return Inspect(verifiedImage,path,AdapterFiles.Shortcuts("Antigravity (CDP)","Antigravity"));
            }
            catch(Exception) { return false; } // A broken optional plugin cannot block the protected app.
        }

        internal static bool Inspect(string verifiedImage,string path,IEnumerable<string> links)
        {
            if (!AdapterFiles.DirectoryOk(path) || !AdapterFiles.DirectoryOk(Path.Combine(path,"sidecars"))) return false;
            var parent=Directory.GetParent(path);
            for(int i=0;i<3;i++,parent=parent.Parent)
                if(parent==null || !AdapterFiles.DirectoryOk(parent.FullName)) return false;
            var manifest=AdapterFiles.Manifest(Path.Combine(path,"plugin.json"));
            string sidecar=Path.Combine(path,"sidecars","context_monitor");
            if (AdapterFiles.Field(manifest,"name")!=Plugin || !AdapterFiles.Version(AdapterFiles.Field(manifest,"version")) ||
                !AdapterFiles.DirectoryOk(sidecar) || !AdapterFiles.FileOk(Path.Combine(sidecar,"main.mjs"),1024*1024) ||
                !AdapterFiles.FileOk(Path.Combine(sidecar,"runtime","out","app","sidecar-bundle.js"),32*1024*1024) ||
                AdapterFiles.Field(AdapterFiles.Manifest(Path.Combine(sidecar,"sidecar.json")),"command")!="node") return false;
            // A changed desktop link has precedence over an older Start-menu copy.
            foreach(string file in links)
            {
                var raw=WallpaperLaunch.ReadLink(file);
                string target=WallpaperLaunch.LocalPath(raw.Item1);
                string[] args=WallpaperLaunch.ParseArguments(raw.Item2);
                if (!AdapterFiles.Same(target,verifiedImage)) return false;
                // A stock shortcut may coexist with a CDP shortcut in the Start menu.
                if (args.Length==0 && AdapterFiles.Same(Path.GetFileName(file),"Antigravity.lnk")) continue;
                return args.Length==1 && args[0]==CdpArgument;
            }
            return false;
        }

        internal static string Configure(string plan,string profile,IDictionary<string,string> environment)
        {
            environment[ActiveFile]=Path.Combine(profile,"DevToolsActivePort");
            return plan+" --remote-debugging-address=127.0.0.1 --remote-debugging-port=0";
        }

        internal static bool HasEndpoint(ManagedSession job,string profile)
        {
            try
            {
                string path=Path.Combine(profile,"DevToolsActivePort");
                if(!job.IsRootRunning || !AdapterFiles.FileOk(path,512)) return false;
                var lines=File.ReadAllLines(path);
                int port;
                return lines.Length==2 && Int32.TryParse(lines[0],out port) && port>=1024 && port<=65535 &&
                    lines[1].StartsWith("/devtools/browser/",StringComparison.Ordinal) &&
                    SocketOwner.LoopbackListener(port,job.RootProcessId)==job.RootProcessId &&
                    job.ContainsProcess(job.RootProcessId) && job.IsRootRunning;
            }
            catch(Exception) { return false; }
        }
    }

    // Only same-install, current-version Code-Codex components are eligible.
    internal sealed class CodexAdapter
    {
        static readonly Regex BundleName=new Regex(@"\Aexplorer-v(?<version>\d{1,8}\.\d{1,8}\.\d{1,8})(?<style>(?:-(?:left|right))?(?:-[0-9]{1,3}px)?)\.js\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        internal string Version,Style,Runtime,Home;
        internal string[] Options=new string[0];
        internal int Selected=-1;
        internal bool Repaired;
        internal string AttemptKey;
        internal bool Suppressed;
        internal string Reason="未匹配插件，使用受保护的原版";
        internal WallpaperLaunch Launcher
        {
            get { return Selected>=0 && Selected<Options.Length ? new WallpaperLaunch(Runtime,Options[Selected],Home) : null; }
        }

        internal static CodexAdapter Scan(string root)
        {
            try
            {
                var home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Code-Codex");
                return Inspect(home,AdapterFiles.Shortcuts("Codex","Code-Codex"),root);
            }
            catch(Exception) { return new CodexAdapter {Reason="插件无法核实，使用受保护的原版"}; }
        }

        internal static CodexAdapter Inspect(string home,IEnumerable<string> links,string root)
        {
            var plan=new CodexAdapter {Home=home};
            var integration=Path.Combine(home,"integration");
            var versions=Path.Combine(home,"versions");
            var pointer=Path.Combine(home,"current-version");
            if (!Path.IsPathRooted(home) || home.StartsWith(@"\\") || !AdapterFiles.DirectoryOk(home) ||
                !AdapterFiles.DirectoryOk(integration) || !AdapterFiles.DirectoryOk(versions) || !AdapterFiles.FileOk(pointer,64)) return plan;
            string version=File.ReadAllText(pointer,Encoding.UTF8).Trim();
            if (!AdapterFiles.Version(version)) return plan;
            plan.Version=version;
            var folder=Path.Combine(versions,version);
            if (!AdapterFiles.DirectoryOk(folder)) return plan;
            var managed=Path.Combine(folder,"code-codex-managed.exe");
            if (!AdapterFiles.FileOk(managed,256*1024*1024))
            {
                var twin=Path.Combine(folder,"code-codex.exe");
                if (!AdapterFiles.FileOk(twin,256*1024*1024))
                { plan.Reason="受管插件不兼容，使用受保护的原版"; return plan; }
                managed=twin;
                plan.Repaired=true;
            }
            if(!WallpaperLaunch.SupportsSelectiveExit(managed))
            {
                plan.Suppressed=true;
                plan.Reason="壁纸启动器未通过退出安全核验，使用受保护的原版";
                return plan;
            }
            plan.Runtime=managed;
            string preferred=null;
            foreach(string file in links)
            {
                var raw=WallpaperLaunch.ReadLink(file);
                string target=WallpaperLaunch.LocalPath(raw.Item1);
                if(target==null || !AdapterFiles.Same(Path.GetDirectoryName(target),home) ||
                    !Regex.IsMatch(Path.GetFileName(target),@"\ACodeCodex(?:-[0-9]+\.[0-9]+\.[0-9]+)?\.exe\z",RegexOptions.IgnoreCase)) continue;
                var args=WallpaperLaunch.ParseArguments(raw.Item2);
                string bundle=null;
                if(args.Length==3 && args[0]=="run" && args[1]=="--ui-bundle") bundle=args[2];
                if(args.Length==2 && args[0]=="run" && args[1].StartsWith("--ui-bundle=",StringComparison.Ordinal)) bundle=args[1].Substring(12);
                bundle=WallpaperLaunch.LocalPath(bundle);
                if(bundle==null || !AdapterFiles.Same(Path.GetDirectoryName(bundle),integration)) return plan;
                Match old=BundleName.Match(Path.GetFileName(bundle));
                if(!old.Success || (File.Exists(target) && !AdapterFiles.FileOk(target,256*1024*1024))) return plan;
                plan.Style=old.Groups["style"].Value.ToLowerInvariant();
                preferred=bundle;
                break;
            }
            if(preferred==null || !File.Exists(Path.Combine(home,"CodeCodex.exe")))
            {
                var manifest=AdapterFiles.Manifest(Path.Combine(integration,"shortcut-manifest.json"));
                string shim=Path.Combine(home,"CodeCodex-"+version+".exe");
                if(AdapterFiles.Field(manifest,"owner")!="code-codex" || AdapterFiles.Field(manifest,"installedVersion")!=version ||
                    !AdapterFiles.Same(AdapterFiles.Field(manifest,"launcherPath"),shim) || !AdapterFiles.FileOk(shim,256*1024*1024)) return plan;
            }
            var choices=Directory.EnumerateFiles(integration,"explorer-v"+version+"*.js").Where(f=>{
                var m=BundleName.Match(Path.GetFileName(f));
                return m.Success && m.Groups["version"].Value==version && AdapterFiles.FileOk(f,64*1024*1024);
            }).Take(9).OrderBy(f=>f,StringComparer.OrdinalIgnoreCase).ToArray();
            if(choices.Length==0 || choices.Length>8) return plan;
            plan.Options=choices;
            plan.Selected=Array.FindIndex(choices,p=>AdapterFiles.Same(p,preferred));
            if(plan.Selected<0)
            {
                plan.Repaired=true;
                if(plan.Style!=null) plan.Selected=Array.FindIndex(choices,p=>Variant(p)==plan.Style);
                if(plan.Selected<0 && choices.Length==1) plan.Selected=0;
                if(plan.Selected<0) plan.LoadChoice(root);
            }
            if(plan.Selected>=0)
            {
                var file=choices[plan.Selected];
                plan.AttemptKey=version+"|"+managed+"|"+File.GetLastWriteTimeUtc(managed).Ticks+"|"+file+"|"+File.GetLastWriteTimeUtc(file).Ticks;
            }
            plan.Reason=plan.Selected<0 ? "有多个样式，暂用受保护的原版" : plan.Repaired ? "已重新匹配插件" : "插件已匹配";
            return plan;
        }

        internal CodexAdapter AvoidFailedLaunch(string failed)
        {
            if(!String.IsNullOrEmpty(failed) && failed==AttemptKey)
            {
                Selected=-1; Suppressed=true;
                Reason="插件上次启动失败，暂用受保护的原版";
            }
            return this;
        }

        internal static string Variant(string file)
        { return BundleName.Match(Path.GetFileName(file)).Groups["style"].Value.ToLowerInvariant(); }

        // Store an index only, bound to the installed runtime, previous style and complete candidate set.
        internal string Fingerprint()
        {
            var parts=new List<string>{Version,Style,AdapterFiles.Hash(Runtime)};
            foreach(string file in Options) { parts.Add(Variant(file)); parts.Add(AdapterFiles.Hash(file)); }
            using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(String.Join("|",parts)))) return AdapterFiles.Hash(stream);
        }
        static string Cache(string root) { return Path.Combine(root,"codex-adapter-choice.txt"); }
        void LoadChoice(string root)
        {
            string path=Cache(root);
            if (!AdapterFiles.FileOk(path,96)) return;
            string[] saved=File.ReadAllText(path).Split('/');
            int index;
            if(saved.Length==2 && Int32.TryParse(saved[1],out index) && index>=0 && index<Options.Length && saved[0]==Fingerprint())
                Selected=index;
        }
        internal void SaveChoice(string root,int index)
        {
            if(Selected>=0 || index<0 || index>=Options.Length) throw new InvalidOperationException();
            string path=Cache(root),tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(tmp,Fingerprint()+"/"+index,Encoding.ASCII);
                if(File.Exists(path)) File.Replace(tmp,path,null); else File.Move(tmp,path);
            }
            finally { if(File.Exists(tmp)) File.Delete(tmp); }
        }
    }
}
