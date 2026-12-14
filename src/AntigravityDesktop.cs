using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexLink
{
    // Invoked only by the user-requested adaptation. Discovery and launch are read-only.
    internal static class AntigravityDesktop
    {
        const string Native="Antigravity.lnk", Extra="Antigravity (CDP).lnk";
        internal const string Preserved="桌面快捷方式有自定义设置，已保留";
        internal const string Merged="桌面入口已合并";
        internal const string Skipped="未能合并桌面入口，请检查快捷方式和文件权限";
        static readonly object Gate=new object();

        internal static string Adapt(string verifiedImage,bool monitorReady)
        {
            try
            {
                string desktop=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if(!LocalFolder(desktop) || !LocalFolder(local)) return Skipped;
                lock(Gate)
                {
                    string note=Merge(verifiedImage,monitorReady,desktop,local);
                    if(note==Merged) SHChangeNotify(0x1000,5,desktop,IntPtr.Zero);
                    return note;
                }
            }
            catch (Exception) { return Skipped; }
        }

        [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern void SHChangeNotify(int change,int type,string folder,IntPtr unused);

        static bool LocalFolder(string path)
        {
            if(!AdapterFiles.Same(WallpaperLaunch.LocalPath(path),path) || !Directory.Exists(path)) return false;
            for(var dir=new DirectoryInfo(path);dir!=null;dir=dir.Parent)
                if((dir.Attributes&FileAttributes.ReparsePoint)!=0) return false;
            return true;
        }

        static bool IsLink(string path,string image,bool allowPlain,out bool cdp)
        {
            cdp=false;
            if(!AdapterFiles.FileOk(path,131072) ||
                (File.GetAttributes(path)&(FileAttributes.ReadOnly|FileAttributes.Hidden|FileAttributes.System))!=0) return false;
            using(var reader=new BinaryReader(File.OpenRead(path)))
            {
                if(reader.BaseStream.Length<76 || reader.ReadInt32()!=76) return false;
                reader.BaseStream.Position=20;
                if((reader.ReadUInt32()&0x2000)!=0) return false; // Run as administrator
                reader.BaseStream.Position=60;
                if(reader.ReadInt32()!=1 || reader.ReadUInt16()!=0) return false; // window state, hotkey
            }
            var raw=WallpaperLaunch.ReadLink(path);
            if(!AdapterFiles.Same(WallpaperLaunch.LocalPath(raw.Item1),image)) return false;
            cdp=raw.Item2==MonitorAdapter.CdpArgument;
            return cdp || (allowPlain && String.IsNullOrWhiteSpace(raw.Item2));
        }

        static bool SameFile(string path,string hash)
        {
            return AdapterFiles.FileOk(path,131072) && AdapterFiles.Hash(path)==hash;
        }

        static void SaveBackup(string path,byte[] bytes)
        {
            if(File.Exists(path) && !AdapterFiles.FileOk(path,131072)) throw new IOException();
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                { output.Write(bytes,0,bytes.Length); output.Flush(true); }
                string hash=AdapterFiles.Hash(new MemoryStream(bytes,false));
                if(!SameFile(temp,hash)) throw new IOException();
                if(File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
                if(!SameFile(path,hash)) throw new IOException();
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }

        internal static string Merge(string verifiedImage,bool monitorReady,string desktop,string local)
        {
            if(!LocalFolder(desktop) || !LocalFolder(local)) return Skipped;
            string main=Path.Combine(desktop,Native), extra=Path.Combine(desktop,Extra);
            if(!File.Exists(extra)) return "";
            if(!monitorReady) return "未匹配 CDP，已保留桌面入口";
            bool active=false,cdp;
            bool exists=File.Exists(main);
            if(!IsLink(extra,verifiedImage,false,out cdp) ||
                (exists && !IsLink(main,verifiedImage,true,out active))) return Preserved;

            // Preserve the normal shortcut's icon, description, working directory and shell identity.
            // Only the already-verified, single plugin argument is transferred.
            using(var lease=File.Open(verifiedImage,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                BrowserApp.Antigravity.VerifyImage(verifiedImage);
                string original=exists ? AdapterFiles.Hash(main) : "";
                string plugin=AdapterFiles.Hash(extra);
                string folder=local;
                foreach(var name in new[]{"CodexLink","DesktopLinks","latest_backup"})
                {
                    folder=Path.Combine(folder,name);
                    Directory.CreateDirectory(folder);
                    if(!LocalFolder(folder)) return Skipped;
                }
                string primaryBackup=Path.Combine(folder,Native+".bin"), pluginBackup=Path.Combine(folder,Extra+".bin");
                string temp=Path.Combine(desktop,".CodexLink-"+Guid.NewGuid().ToString("N")+".tmp");
                try
                {
                    string ready=active ? original : plugin;
                    if(exists && !active)
                    {
                        WallpaperLaunch.CopyWithArguments(main,temp,MonitorAdapter.CdpArgument);
                        if(!IsLink(temp,verifiedImage,false,out cdp)) return Skipped;
                        ready=AdapterFiles.Hash(temp);
                        SaveBackup(primaryBackup,File.ReadAllBytes(main));
                        if(!SameFile(primaryBackup,original)) return Skipped;
                    }
                    SaveBackup(pluginBackup,File.ReadAllBytes(extra));
                    if(!SameFile(pluginBackup,plugin)) return Skipped;
                    SaveBackup(Path.Combine(folder,"merge.txt"),Encoding.UTF8.GetBytes(
                        "Operation="+Guid.NewGuid().ToString("N")+"\r\nDesktop="+desktop+
                        "\r\nNativeBefore="+original+"\r\nNativeAfter="+ready+"\r\nDuplicateBefore="+plugin+
                        "\r\nSavedNative="+(exists && !active ? primaryBackup : "")+"\r\nSavedDuplicate="+pluginBackup+"\r\n"));
                    if(!SameFile(extra,plugin) || (exists && !SameFile(main,original))) return Preserved;
                    if(!exists) File.Move(extra,main);
                    else
                    {
                        if(!active)
                        {
                            if(!SameFile(temp,ready)) return Skipped;
                            File.Replace(temp,main,null);
                        }
                        if(!SameFile(main,ready) || !IsLink(main,verifiedImage,false,out cdp) ||
                            !SameFile(extra,plugin) || !SameFile(pluginBackup,plugin)) return Skipped;
                        File.Delete(extra);
                    }
                    return SameFile(main,ready) && !File.Exists(extra) ? Merged : Skipped;
                }
                finally { if(File.Exists(temp)) File.Delete(temp); }
            }
        }
    }
}
