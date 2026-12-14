using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    internal sealed class UuRemoteRoute : IDisposable
    {
        const string Publisher="NetEase (Hangzhou) Network Co., Ltd";
        const string Outbound="UU-Physical";
        readonly string[] candidates;
        readonly List<string> verified=new List<string>();
        readonly List<IDisposable> locks=new List<IDisposable>();

        UuRemoteRoute(string bin)
        {
            candidates=Path.IsPathRooted(bin) && bin.IndexOfAny(new[]{',','(',')'})<0
                ? new[]{"GameViewerServer.exe","GameViewer.exe"}.Select(name=>Path.Combine(bin,name)).ToArray()
                : new string[0];
        }

        internal IEnumerable<string> Images {get {return verified.AsReadOnly();}}

        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);

        internal static UuRemoteRoute Open()
        {
            string programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string vendor=Path.Combine(programFiles,"Netease");
            string install=Path.Combine(vendor,"GameViewer");
            string bin=Path.Combine(install,"bin");
            var route=new UuRemoteRoute(bin);
            if(route.candidates.Length==0 || !Directory.Exists(bin)) return route;
            try
            {
                foreach(string dir in new[]{vendor,install,bin})
                {
                    // Each directory stays at its original name while a path-based rule is active.
                    var handle=CreateFile(dir,0,3,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
                    route.locks.Add(handle);
                    if(handle.IsInvalid || !SamePath(dir,handle) || (File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("UU installation directory changed.");
                }
                foreach(string path in route.candidates) route.AcquireImage(path);
            }
            catch(Exception e)
            {
                route.Dispose();
                if(!OptionalInstallError(e)) throw;
            }
            if(route.verified.Count==0) route.Dispose();
            return route;
        }

        static bool SamePath(string expected,SafeFileHandle handle)
        {
            return string.Equals(expected,WindowsPath.FromHandle(handle),StringComparison.OrdinalIgnoreCase);
        }

        static bool OptionalInstallError(Exception e)
        {
            return e is IOException || e is UnauthorizedAccessException || e is SecurityException ||
                e is System.ComponentModel.Win32Exception;
        }

        void AcquireImage(string path)
        {
            FileStream image=null;
            try
            {
                image=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(!SamePath(path,image.SafeFileHandle) || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 ||
                    !string.Equals(FileVersionInfo.GetVersionInfo(path).OriginalFilename,Path.GetFileName(path),StringComparison.OrdinalIgnoreCase) ||
                    !AuthenticodePublisher.IsValid(path,Publisher)) return;
                locks.Add(image);
                verified.Add(path);
                image=null;
            }
            catch(Exception e) {if(!OptionalInstallError(e)) throw;}
            finally {if(image!=null) image.Dispose();}
        }

        internal void Configure(Dictionary<string,object> config,string physicalInterface)
        {
            var rules=((string[])config["rules"]).ToList();
            int beforeUdp=rules.IndexOf("NETWORK,UDP,REJECT");
            if(beforeUdp<0) throw new InvalidOperationException("TUN UDP rule missing.");
            foreach(string path in candidates)
            {
                string action=verified.Contains(path) ? Outbound : "REJECT";
                rules.Insert(beforeUdp++,"AND,((IN-TYPE,TUN),(PROCESS-PATH,"+path+")),"+action);
            }
            config["rules"]=rules.ToArray();
            if(verified.Count==0) return;
            var proxies=((object[])config["proxies"]).ToList();
            proxies.Add(new Dictionary<string,object>{{"name",Outbound},{"type","direct"},{"udp",true},{"interface-name",physicalInterface}});
            config["proxies"]=proxies.ToArray();
        }

        public void Dispose()
        {
            for(int i=locks.Count-1;i>=0;i--) locks[i].Dispose();
            locks.Clear();
            verified.Clear();
        }
    }
}
