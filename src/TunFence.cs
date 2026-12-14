using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace CodexLink
{
    // Dynamic ALE filters disappear when their owning process or session exits.
    // The app ID and user SID limit each block to one executable and one user.
    internal sealed partial class TunFence : IDisposable
    {
        static readonly Guid V4=new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        static readonly Guid V6=new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        static readonly Guid Sublayer=new Guid("eebecc03-ced4-4380-819a-2734397b2b74");
        static readonly Guid AppId=new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971");
        static readonly Guid UserId=new Guid("af043a0a-b34d-4f86-979c-c90371af6e66");
        static readonly Guid Flags=new Guid("632ce23b-5167-435c-86d7-e903684aa80c");
        static readonly Guid NextInterface=new Guid("93ae8f5b-7f6f-4719-98c8-14e97429ef04");
        IntPtr engine;

        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
        struct Display { public string name,description; }
        [StructLayout(LayoutKind.Sequential)]
        struct Session { public Guid key; public Display display; public uint flags,timeout,pid; public IntPtr sid,user; public int kernel; }
        [StructLayout(LayoutKind.Sequential)]
        struct Value { public uint type; public IntPtr data; }
        [StructLayout(LayoutKind.Sequential)]
        struct Condition { public Guid field; public uint match; public Value value; }
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public uint size; public IntPtr data; }
        [StructLayout(LayoutKind.Sequential)]
        struct FilterAction { public uint type; public Guid key; }
        [StructLayout(LayoutKind.Sequential)]
        struct Filter {
            public Guid key; public Display display; public uint flags; public IntPtr provider; public Blob providerData;
            public Guid layer,sublayer; public Value weight; public uint count; public IntPtr conditions;
            public FilterAction action; public ulong context1,context2; public IntPtr reserved; public ulong id; public Value effectiveWeight;
        }

        [DllImport("fwpuclnt.dll")] static extern uint FwpmEngineOpen0(IntPtr server,uint auth,IntPtr identity,ref Session session,out IntPtr engine);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmEngineClose0(IntPtr engine);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionBegin0(IntPtr engine,uint flags);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionCommit0(IntPtr engine);
        [DllImport("fwpuclnt.dll")] static extern void FwpmFreeMemory0(ref IntPtr address);
        [DllImport("fwpuclnt.dll",CharSet=CharSet.Unicode)] static extern uint FwpmGetAppIdFromFileName0(string path,out IntPtr blob);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterAdd0(IntPtr engine,ref Filter filter,IntPtr security,out ulong id);

        static void Check(uint error)
        {
            if(error!=0) throw new IOException("Windows 未能设置应用断线保护（0x"+error.ToString("X8")+"）。",new Win32Exception((int)error));
        }
        static Condition Match(Guid field,uint comparison,uint type,IntPtr value)
        {
            return new Condition {field=field,match=comparison,value=new Value {type=type,data=value}};
        }

        // An unspecified interface means that only loopback is allowed, e.g. account Chrome.
        internal static TunFence Protect(IEnumerable<string> images,ulong? permittedInterface)
        {
            var owner=new TunFence();
            var session=new Session {display=new Display {name="CodexLink 应用断线保护"},flags=1};
            Check(FwpmEngineOpen0(IntPtr.Zero,10,IntPtr.Zero,ref session,out owner.engine));
            try
            {
                Check(FwpmTransactionBegin0(owner.engine,0));
                string sid;
                using(var identity=WindowsIdentity.GetCurrent()) sid=identity.User.Value;
                var descriptor=new RawSecurityDescriptor("D:(A;;CC;;;"+sid+")");
                var bytes=new byte[descriptor.BinaryLength];
                descriptor.GetBinaryForm(bytes,0);
                var memory=new List<IntPtr>();
                try
                {
                    IntPtr sd=Alloc(memory,bytes.Length);
                    Marshal.Copy(bytes,0,sd,bytes.Length);
                    IntPtr user=Alloc(memory,Marshal.SizeOf(typeof(Blob)));
                    Marshal.StructureToPtr(new Blob {size=(uint)bytes.Length,data=sd},user,false);
                    var conditions=new List<Condition> {
                        Match(AppId,0,12,IntPtr.Zero), Match(UserId,0,14,user),
                        Match(Flags,8,3,new IntPtr(1)) // No IS_LOOPBACK flag.
                    };
                    if(permittedInterface.HasValue)
                    {
                        IntPtr luid=Alloc(memory,8);
                        Marshal.WriteInt64(luid,unchecked((long)permittedInterface.Value));
                        conditions.Add(Match(NextInterface,10,4,luid));
                    }
                    int stride=Marshal.SizeOf(typeof(Condition));
                    var block=Alloc(memory,stride*conditions.Count);
                    for(int i=1;i<conditions.Count;i++) Marshal.StructureToPtr(conditions[i],IntPtr.Add(block,i*stride),false);
                    foreach(string path in images)
                    {
                        IntPtr app;
                        Check(FwpmGetAppIdFromFileName0(Path.GetFullPath(path),out app));
                        try
                        {
                            Marshal.StructureToPtr(Match(AppId,0,12,app),block,false);
                            foreach(var layer in new[]{V4,V6})
                            {
                                var filter=new Filter {display=new Display {name="CodexLink · "+Path.GetFileName(path)},
                                    layer=layer,sublayer=Sublayer,count=(uint)conditions.Count,conditions=block,
                                    action=new FilterAction {type=0x1001}}; // FWP_ACTION_BLOCK
                                ulong id;
                                Check(FwpmFilterAdd0(owner.engine,ref filter,IntPtr.Zero,out id));
                            }
                        }
                        finally { FwpmFreeMemory0(ref app); }
                    }
                    Check(FwpmTransactionCommit0(owner.engine));
                }
                finally { foreach(var address in memory) Marshal.FreeHGlobal(address); }
                return owner;
            }
            catch { owner.Dispose(); throw; }
        }
        static IntPtr Alloc(List<IntPtr> memory,int bytes)
        {
            var address=Marshal.AllocHGlobal(bytes);
            memory.Add(address);
            return address;
        }
        public void Dispose()
        {
            var handle=System.Threading.Interlocked.Exchange(ref engine,IntPtr.Zero);
            if(handle==IntPtr.Zero) return;
            uint error=FwpmEngineClose0(handle);
            if(error!=0) throw new IOException("关闭 Windows 筛选会话失败（0x"+error.ToString("X8")+"）。请退出专线助手后运行离线修复。");
        }
    }
}
