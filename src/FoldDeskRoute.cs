using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    // FoldDesk binds its own UDP socket to the selected NIC. Only its physical
    // WFP path needs a permit. Traffic accidentally sent to the TUN stays blocked.
    internal sealed class FoldDeskRoute : IDisposable
    {
        // Set only from an independently confirmed Windows release digest at build time.
        // There is deliberately no preference, registry or command-line override.
        internal const string ReleaseSha256 = "ABD78D11E31B6F4E12BC96A883F48C395D30EBEFC064D6DEBB422B322A5247D1";
        internal const string PreviousReleaseSha256 = "F37760DBA6E66750F38EAA05594227E1F2BD0FF62C3D68024AE0FCCC2EE86AD7";
        // A media-only release never inherits the ability to establish TCP signaling.
        internal const string SignalReleaseSha256 = "";
        internal static bool SignalCapable(string digest)
        {return ValidDigest(SignalReleaseSha256) && String.Equals(digest,SignalReleaseSha256,StringComparison.OrdinalIgnoreCase);}
        internal static bool Registered(string digest)
        {
            return String.Equals(digest,ReleaseSha256,StringComparison.OrdinalIgnoreCase) ||
                String.Equals(digest,PreviousReleaseSha256,StringComparison.OrdinalIgnoreCase) || SignalCapable(digest);
        }
        internal const int MediaPort = 47990;
        internal static string ImagePath
        {
            get
            {
                string dir=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if(String.IsNullOrEmpty(dir) || !Path.IsPathRooted(dir))throw new IOException("无法确认 Program Files 安装位置。");
                return Path.Combine(dir,"FoldDesk","FoldDeskHost.exe");
            }
        }
        internal static bool ReleaseAvailable { get { return ValidDigest(ReleaseSha256); } }

        internal sealed class Adapter
        {
            internal Guid Id;
            internal ulong Luid;
            internal uint Index;
            public string Name { get; internal set; }
            public override string ToString() { return Name; }
        }

        // MIB_IF_ROW2 from netioapi.h. The final 20 ULONG64s are link statistics.
        [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
        struct InterfaceRow
        {
            public ulong Luid; public uint Index; public Guid Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=257)] public string Alias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=257)] public string Description;
            public uint AddressLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst=64)] public byte[] LinkAddresses;
            public uint Mtu, Type, TunnelType, MediaType, PhysicalMedium, AccessType, Direction;
            public byte Flags;
            public uint OperStatus, AdminStatus, MediaConnectState;
            public Guid NetworkId;
            public uint ConnectionType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst=20)] public ulong[] Statistics;
        }

        [DllImport("iphlpapi.dll")] static extern uint ConvertInterfaceGuidToLuid(ref Guid id,out ulong luid);
        [DllImport("iphlpapi.dll")] static extern uint GetIfEntry2(ref InterfaceRow row);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);

        readonly List<IDisposable> handles=new List<IDisposable>();
        internal readonly Adapter Selected;
        internal string VerifiedDigest {get;private set;}
        internal DateTime ImageChangedUtc {get;private set;}
        [StructLayout(LayoutKind.Sequential)]
        struct FileTimes {public long Created,Access,Write,Change;public uint Attributes;}
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out FileTimes times,uint size);
        TunFence permit;
        bool disposed;
        internal bool Permitted {get {return permit!=null;}}
        FoldDeskRoute(Adapter selected) {Selected=selected;}

        static Adapter Resolve(Guid id)
        {
            ulong luid;
            if(id==Guid.Empty || ConvertInterfaceGuidToLuid(ref id,out luid)!=0) return null;
            var row=new InterfaceRow{Luid=luid,LinkAddresses=new byte[64],Statistics=new ulong[20]};
            if(GetIfEntry2(ref row)!=0 || row.Id!=id || row.Luid!=luid || row.OperStatus!=1 ||
                (row.Flags & 0x83)!=1 || row.TunnelType!=0 || row.Type==24 || row.Type==23 || row.Type==131) return null;
            return new Adapter{Id=id,Luid=luid,Index=row.Index,Name=row.Alias};
        }

        internal static Adapter[] Choices()
        {
            var result=new List<Adapter>();
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid id;
                if(!Guid.TryParse(nic.Id,out id)) continue;
                var physical=Resolve(id);
                if(physical!=null) result.Add(physical);
            }
            return result.OrderBy(a=>a.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        static bool ValidDigest(string value)
        {
            return value!=null && value.Length==64 && value.All(Uri.IsHexDigit);
        }

        internal static FoldDeskRoute Verify(Guid adapterId) {return VerifyImage(adapterId,null);}
        internal static FoldDeskRoute VerifyPinned(Guid adapterId,string digest)
        {
            if(!Registered(digest))throw new InvalidDataException("该 Fold Desk 发行版未登记。");
            return VerifyRelease(adapterId,digest);
        }

        static FoldDeskRoute VerifyRelease(Guid adapterId,string expected)
        {
            if(!ValidDigest(expected)) throw new InvalidDataException("尚未登记 FoldDesk 的 Windows 发行校验值。");
            return VerifyImage(adapterId,expected);
        }
        static FoldDeskRoute VerifyImage(Guid adapterId,string expected)
        {
            var adapter=Resolve(adapterId);
            if(adapter==null) throw new IOException("所选物理网卡已断开或变更，请重新选择。");
            var route=new FoldDeskRoute(adapter);
            try
            {
                string image=ImagePath;
                string install=Path.GetDirectoryName(image);
                foreach(string directory in new[]{Path.GetDirectoryName(install),install})
                {
                    var handle=CreateFile(directory,0,3,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
                    route.handles.Add(handle);
                    if(handle.IsInvalid) throw new IOException("请先将确认过的发行版安装到 Program Files 下的 FoldDesk 文件夹。");
                    CheckPath(directory,handle);
                }
                var file=new FileStream(image,FileMode.Open,FileAccess.Read,FileShare.Read);
                route.handles.Add(file);
                CheckPath(image,file.SafeFileHandle);
                using(var sha=SHA256.Create())
                {
                    string actual=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
                    if(expected==null?!Registered(actual):!String.Equals(actual,expected,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("FoldDeskHost.exe 与已确认的发行版不符。");
                    route.VerifiedDigest=actual;
                    FileTimes times;
                    if(GetFileInformationByHandleEx(file.SafeFileHandle,0,out times,(uint)Marshal.SizeOf(typeof(FileTimes))))
                        route.ImageChangedUtc=DateTime.FromFileTimeUtc(Math.Max(times.Created,Math.Max(times.Write,times.Change)));
                }
                return route;
            }
            catch {route.Dispose();throw;}
        }

        static void CheckPath(string path,SafeFileHandle handle)
        {
            if(!String.Equals(path,WindowsPath.FromHandle(handle),StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("FoldDesk 安装目录或程序指向了其他位置。");
        }

        internal void SetProtection(bool guarded)
        {
            if(disposed) throw new ObjectDisposedException("FoldDeskRoute");
            var current=Resolve(Selected.Id);
            if(current==null || current.Luid!=Selected.Luid)
            {
                Dispose();
                throw new IOException("所选物理网卡已变更，已撤销本次许可。");
            }
            if(guarded && permit==null) permit=TunFence.OpenFoldDeskMedia(Selected.Luid);
            if(!guarded && permit!=null){permit.Dispose();permit=null;}
        }
        internal bool AdapterStillSelected()
        {
            var now=Resolve(Selected.Id);
            return !disposed && now!=null && now.Luid==Selected.Luid && now.Index==Selected.Index;
        }

        public void Dispose()
        {
            if(disposed)return;
            if(permit!=null){permit.Dispose();permit=null;}
            for(int i=handles.Count-1;i>=0;i--) handles[i].Dispose();
            handles.Clear();disposed=true;
        }
    }

    internal sealed partial class TunFence
    {
        // Independent of the upstream/core lease. Closing this dynamic session
        // atomically withdraws both address-family permits without changing the block.
        internal static TunFence OpenFoldDeskMedia(ulong physicalLuid)
        {
            var lease=Engine(true);
            try
            {
                IntPtr app;Check(FwpmGetAppIdFromFileName0(FoldDeskRoute.ImagePath,out app));
                try
                {
                    var address=Marshal.AllocHGlobal(sizeof(long));
                    try
                    {
                        Marshal.WriteInt64(address,unchecked((long)physicalLuid));
                        lease.Transaction(delegate {
                            foreach(Guid layer in new[]{V4,V6})
                                lease.Rule(layer,0,true,Match(AppId,0,12,app),Match(NextInterface,0,4,address),
                                    Match(Protocol,0,1,new IntPtr(17)),Match(LocalPort,0,2,new IntPtr(FoldDeskRoute.MediaPort)));
                        });
                    }
                    finally {Marshal.FreeHGlobal(address);}
                }
                finally {FwpmFreeMemory0(ref app);}
                return lease;
            }
            catch {lease.Dispose();throw;}
        }
    }
}
