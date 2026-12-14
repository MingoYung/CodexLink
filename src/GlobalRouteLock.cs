using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CodexLink
{
    internal sealed partial class TunFence
    {
        // Keep the known keys for status readers, including the independent login worker.
        // Filters are owned by a dynamic session for the entire lifetime of the connection.
        const uint DynamicSession=1, PersistentFilter=1;
        const string BlockName="CodexLink · 阻止公网直连", PermitName="CodexLink · TUN 传输";
        bool dynamicSession;
        bool ownsBlock;
        static readonly Guid GlobalLayer=new Guid("232fc192-a6a8-48a1-b65e-296230dae313");
        static readonly Guid Protocol=new Guid("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
        static readonly Guid LocalPort=new Guid("0c1ba1af-5765-453f-af22-a8f791ac775b");
        static readonly Guid RemotePort=new Guid("c35a604d-d22b-4e1a-91b4-68f674ee674b");
        const uint MissingFilter=0x80320003, AlreadyExists=0x80320009;
        [StructLayout(LayoutKind.Sequential)]
        struct SubLayer {public Guid key;public Display display;public ushort flags;public IntPtr provider;public Blob data;public ushort weight;}
        [DllImport("fwpuclnt.dll")] static extern uint FwpmSubLayerAdd0(IntPtr engine,ref SubLayer layer,IntPtr security);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterDeleteByKey0(IntPtr engine,ref Guid key);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmFilterGetByKey0(IntPtr engine,ref Guid key,out IntPtr filter);
        [DllImport("fwpuclnt.dll")] static extern uint FwpmTransactionAbort0(IntPtr engine);

        static Guid GlobalKey(int number) {return new Guid("a8372c8a-9564-48e5-b0eb-"+number.ToString("x12"));}
        static TunFence Engine(bool dynamic)
        {
            var owner=new TunFence {dynamicSession=dynamic};
            var session=new Session {display=new Display {name="CodexLink 全局出口保护"},flags=dynamic?DynamicSession:0u,timeout=3000};
            Check(FwpmEngineOpen0(IntPtr.Zero,10,IntPtr.Zero,ref session,out owner.engine));
            return owner;
        }
        static bool Exists(IntPtr engine,Guid key)
        {
            IntPtr data;uint result=FwpmFilterGetByKey0(engine,ref key,out data);
            if(result==MissingFilter) return false;
            Check(result);FwpmFreeMemory0(ref data);return true;
        }
        internal static bool GlobalBlocked()
        {
            using(var owner=Engine(false))
                return Exists(owner.engine,GlobalKey(1)) || Exists(owner.engine,GlobalKey(2));
        }
        void Transaction(Action action)
        {
            Check(FwpmTransactionBegin0(engine,0));
            try {action();Check(FwpmTransactionCommit0(engine));}
            catch {FwpmTransactionAbort0(engine);throw;}
        }
        void Rule(Guid layer,int number,bool permit,params Condition[] conditions)
        {
            if(!dynamicSession) throw new InvalidOperationException("全局规则需要动态会话。");
            Guid key=number==0 ? Guid.NewGuid() : GlobalKey(number);
            int stride=Marshal.SizeOf(typeof(Condition));
            var memory=Marshal.AllocHGlobal(stride*conditions.Length);
            try {
                for(int i=0;i<conditions.Length;i++) Marshal.StructureToPtr(conditions[i],IntPtr.Add(memory,i*stride),false);
                var filter=new Filter {key=key,display=new Display {name=permit?PermitName:BlockName},
                    flags=0,layer=layer,sublayer=GlobalLayer,
                    weight=new Value{type=1,data=new IntPtr(permit?14:1)},count=(uint)conditions.Length,conditions=memory,
                    action=new FilterAction{type=permit?0x1002u:0x1001u}};
                ulong id;Check(FwpmFilterAdd0(engine,ref filter,IntPtr.Zero,out id));
            } finally {Marshal.FreeHGlobal(memory);}
        }
        // Global routes and connection filters are machine-wide. The object's lifetime
        // spans the asynchronous startup and the active tunnel, across Windows sessions.
        internal static EventWaitHandle AcquireGlobalOwner()
        {
            bool created;
            var handle=new EventWaitHandle(false,EventResetMode.ManualReset,@"Global\CodexLink.TunOwner.232fc192",out created);
            if(created) return handle;
            handle.Dispose();
            throw new IOException("专线服务正在使用或修复网络。请先关闭服务，或等待本次操作结束后重试。");
        }
        internal static TunFence OpenGlobalTransport(string coreImage)
        {
            // A shared, non-enforcing sublayer can be referenced from several sessions.
            // Reuse an existing installation as-is, including its weight.
            using(var shared=Engine(false)) shared.Transaction(delegate {
                var sub=new SubLayer{key=GlobalLayer,display=new Display{name="CodexLink · 全局专线"},flags=0,weight=0x8000};
                uint result=FwpmSubLayerAdd0(shared.engine,ref sub,IntPtr.Zero);
                if(result!=AlreadyExists) Check(result);
            });
            var lease=Engine(true);
            try {
                IntPtr app;Check(FwpmGetAppIdFromFileName0(Path.GetFullPath(coreImage),out app));
                try {lease.Transaction(delegate {
                    foreach(var layer in new[]{V4,V6}) lease.Rule(layer,0,true,Match(AppId,0,12,app));
                });} finally {FwpmFreeMemory0(ref app);}
                return lease;
            } catch {lease.Dispose();throw;}
        }
        internal void BlockDirectTraffic()
        {
            // Never skip a collision. Roll back the whole transaction if any slot is occupied.
            Transaction(delegate {
                var physical=Match(Flags,8,3,new IntPtr(1));
                Rule(V4,1,false,physical);
                Rule(V6,2,false,physical);
                IntPtr service;
                Check(FwpmGetAppIdFromFileName0(Path.Combine(Environment.SystemDirectory,"svchost.exe"),out service));
                try {
                    Rule(V4,3,true,Match(AppId,0,12,service),Match(Protocol,0,1,new IntPtr(17)),
                        Match(LocalPort,0,2,new IntPtr(68)),Match(RemotePort,0,2,new IntPtr(67)));
                    Rule(V6,4,true,Match(AppId,0,12,service),Match(Protocol,0,1,new IntPtr(17)),
                        Match(LocalPort,0,2,new IntPtr(546)),Match(RemotePort,0,2,new IntPtr(547)));
                } finally {FwpmFreeMemory0(ref service);}
            });
            ownsBlock=true;
        }
        internal bool BlockIntact()
        {
            return Exists(engine,GlobalKey(1)) && Exists(engine,GlobalKey(2));
        }

        internal void CloseTransport()
        {
            // Only this dynamic session can delete its rules. Even if the transaction
            // fails (e.g. BFE restarted), close the session to release every exception too.
            try
            {
                if(!ownsBlock) return;
                Transaction(delegate {
                    for(int i=1;i<=4;i++)
                    {
                        var key=GlobalKey(i);
                        uint result=FwpmFilterDeleteByKey0(engine,ref key);
                        if(result!=MissingFilter) Check(result);
                    }
                });
            }
            catch(IOException) { /* Session close below is the independent fallback. */ }
            finally {Dispose();}
        }

        internal void AllowTunnel(ulong luid)
        {
            IntPtr address=Marshal.AllocHGlobal(8);
            try {
                Marshal.WriteInt64(address,unchecked((long)luid));
                Transaction(delegate {
                    foreach(var layer in new[]{V4,V6}) Rule(layer,0,true,Match(NextInterface,0,4,address));
                });
            } finally {Marshal.FreeHGlobal(address);}
        }
        internal void AllowPhysicalApplications(IEnumerable<string> paths,ulong physicalLuid)
        {
            IntPtr address=Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(address,unchecked((long)physicalLuid));
                Transaction(delegate {
                    foreach(string path in paths)
                    {
                        IntPtr app;
                        Check(FwpmGetAppIdFromFileName0(path,out app));
                        try
                        {
                            foreach(Guid layer in new[]{V4,V6})
                                foreach(int protocol in new[]{6,17})
                                    Rule(layer,0,true,Match(AppId,0,12,app),Match(NextInterface,0,4,address),
                                        Match(Protocol,0,1,new IntPtr(protocol)));
                        }
                        finally {FwpmFreeMemory0(ref app);}
                    }
                });
            }
            finally {Marshal.FreeHGlobal(address);}
        }

        static bool LegacyRule(IntPtr engine,int number)
        {
            var key=GlobalKey(number);
            IntPtr data;
            uint result=FwpmFilterGetByKey0(engine,ref key,out data);
            if(result==MissingFilter) return false;
            Check(result);
            try {
                var rule=(Filter)Marshal.PtrToStructure(data,typeof(Filter));
                bool block=number<=2;
                if(rule.key!=key || rule.sublayer!=GlobalLayer || rule.layer!=(number%2==1?V4:V6) ||
                    (rule.flags&PersistentFilter)==0 || rule.provider!=IntPtr.Zero ||
                    rule.action.type!=(block?0x1001u:0x1002u) || rule.count!=(block?1u:4u) ||
                    rule.display.name!=(block?BlockName:PermitName))
                    throw new IOException("规则 "+key+" 正在使用或与旧版签名不符，已保留。请关闭专线服务后重试。");
                return true;
            }
            finally {FwpmFreeMemory0(ref data);}
        }

        // The caller holds AcquireGlobalOwner from inspection through the post-commit read.
        // Upgrade only exact legacy rules. Never edit the registry or reset another VPN.
        internal static int RecoverLegacyUnderOwner()
        {
            int removed=0;
            using(var owner=Engine(false))
            {
                int first=1;
                while(first<=4 && !Exists(owner.engine,GlobalKey(first))) first++;
                if(first>4) return 0;
                owner.Transaction(delegate {
                    for(int i=1;i<=4;i++)
                    {
                        if(!LegacyRule(owner.engine,i)) continue;
                        var key=GlobalKey(i);
                        Check(FwpmFilterDeleteByKey0(owner.engine,ref key));
                        removed++;
                    }
                });
                for(int i=1;i<=4;i++)
                    if(Exists(owner.engine,GlobalKey(i))) throw new IOException("Windows 仍报告专线规则 "+GlobalKey(i)+"，请重试离线修复。");
            }
            return removed;
        }
        internal static void ReleaseGlobal()
        {
            using(AcquireGlobalOwner())
                if(RecoverLegacyUnderOwner()>0) DnsFlushResolverCache();
        }
        internal static bool FlushDns() {return DnsFlushResolverCache();}
        [DllImport("dnsapi.dll")] static extern bool DnsFlushResolverCache();
    }
}
