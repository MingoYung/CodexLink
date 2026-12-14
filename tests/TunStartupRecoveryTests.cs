using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace CodexLink
{
    // In this test executable only, these managed methods replace the WFP/DNS
    // imports. Filter IDs are unique per generation, even if a key is reused.
    internal sealed partial class TunFence
    {
        sealed class TestEngine
        {
            internal bool Dynamic;
            internal Dictionary<Guid,TestRule> TransactionRules;
        }
        sealed class TestRule
        {
            internal ulong Id;
            internal IntPtr Owner;
            internal Guid Layer;
            internal string SolePermitImage;
            internal int Slot;
        }
        static readonly Dictionary<IntPtr,TestEngine> engines = new Dictionary<IntPtr,TestEngine>();
        static readonly Dictionary<IntPtr,string> appIds = new Dictionary<IntPtr,string>();
        static Dictionary<Guid,TestRule> rules = new Dictionary<Guid,TestRule>();
        static readonly Guid foreign = Guid.NewGuid();
        static int engineCounter;
        static int appCounter;
        static ulong filterCounter;
        internal static int FailAddOn;
        internal static bool FailCommit;
        internal static int FailDeleteOn;
        internal static int WrongLayerOn;
        internal static bool IgnoreDelete;
        static readonly HashSet<IntPtr> snapshots=new HashSet<IntPtr>();
        internal static int FlushCount;

        internal static void TestReset()
        {
            if (engines.Count != 0) throw new Exception("Leaked test engine handle");
            if (appIds.Count != 0) throw new Exception("Leaked test app ID");
            rules.Clear();
            rules.Add(foreign,new TestRule {Id=++filterCounter});
            FlushCount=0;
            FailAddOn=0;
            FailCommit=false;
            FailDeleteOn=WrongLayerOn=0;
            IgnoreDelete=false;
            if(snapshots.Count!=0) throw new Exception("Leaked native snapshots");
        }
        internal static bool ForeignIntact {get {return rules.ContainsKey(foreign);}}
        internal static int DynamicCount {get {return rules.Values.Count(r=>r.Owner != IntPtr.Zero);}}
        internal static int DynamicSlots(int slot) {return rules.Values.Count(r=>r.Slot==slot && r.Owner!=IntPtr.Zero);}
        internal static void SimulateOwnerDeath()
        {
            // Windows closes every dynamic engine handle when its owner terminates.
            // No production Dispose/finally is called in this crash simulation.
            foreach (var handle in engines.Keys.ToArray()) FwpmEngineClose0(handle);
        }
        internal static bool OnlyCoreCanReconnect(string image)
        {
            var permits=rules.Values.Where(r=>r.Owner!=IntPtr.Zero).ToArray();
            return permits.Length==2 && new[]{V4,V6}.All(layer=>permits.Count(r=>r.Layer==layer && r.SolePermitImage==image)==1);
        }
        internal static ulong[] TestIds()
        {
            return Enumerable.Range(1,4).Select(i=>{
                TestRule rule;
                return rules.TryGetValue(GlobalKey(i),out rule) ? rule.Id : 0;
            }).ToArray();
        }
        internal static ulong TestSeed(int slot)
        {
            ulong id=++filterCounter;
            rules[GlobalKey(slot)] = new TestRule {Id=id,Slot=slot};
            return id;
        }
        static uint FwpmEngineOpen0(IntPtr server,uint auth,IntPtr identity,ref Session session,out IntPtr engine)
        {
            engine = new IntPtr(++engineCounter);
            engines.Add(engine,new TestEngine {Dynamic=(session.flags & 1) != 0});
            return 0;
        }
        static uint FwpmEngineClose0(IntPtr engine)
        {
            engines.Remove(engine);
            foreach (var key in rules.Where(p=>p.Value.Owner == engine).Select(p=>p.Key).ToArray())
                rules.Remove(key);
            return 0;
        }
        static uint FwpmTransactionBegin0(IntPtr engine,uint flags)
        {
            if (engines.Values.Any(e=>e.TransactionRules != null)) throw new Exception("Overlapping write transactions in fixture");
            engines[engine].TransactionRules=new Dictionary<Guid,TestRule>(rules);
            return 0;
        }
        static uint FwpmTransactionCommit0(IntPtr engine)
        {
            if (FailCommit) {FailCommit=false;return 5;}
            rules=engines[engine].TransactionRules;
            engines[engine].TransactionRules=null;
            return 0;
        }
        static uint FwpmTransactionAbort0(IntPtr engine)
        {
            engines[engine].TransactionRules=null;
            return 0;
        }
        static uint FwpmSubLayerAdd0(IntPtr engine,ref SubLayer layer,IntPtr security)
        {
            if(layer.flags!=0 || layer.weight!=0x8000) throw new Exception("Changed sublayer weight or durable sublayer");
            return 0;
        }
        static uint FwpmGetAppIdFromFileName0(string path,out IntPtr blob)
        {
            blob=new IntPtr(++appCounter);
            appIds.Add(blob,path);
            return 0;
        }
        static void FwpmFreeMemory0(ref IntPtr address)
        {
            if(snapshots.Remove(address))
            {
                Marshal.DestroyStructure(address,typeof(Filter));
                Marshal.FreeHGlobal(address);
            }
            else appIds.Remove(address);
            address=IntPtr.Zero;
        }
        static uint FwpmFilterGetByKey0(IntPtr engine,ref Guid key,out IntPtr filter)
        {
            var snapshot=engines[engine].TransactionRules ?? rules;
            TestRule rule;
            filter=IntPtr.Zero;
            if(!snapshot.TryGetValue(key,out rule)) return MissingFilter;
            bool block=rule.Slot<=2;
            var native=new Filter {
                key=key,flags=rule.Owner==IntPtr.Zero?65u:64u,
                layer=rule.Slot%2==1?V4:V6,sublayer=WrongLayerOn==rule.Slot?Guid.Empty:GlobalLayer,
                id=rule.Id,count=block?1u:4u,action=new FilterAction{type=block?0x1001u:0x1002u},
                display=new Display{name=block?"CodexLink · 阻止公网直连":"CodexLink · TUN 传输"}};
            filter=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Filter)));
            snapshots.Add(filter);
            Marshal.StructureToPtr(native,filter,false);
            return 0;
        }
        static uint FwpmFilterAdd0(IntPtr engine,ref Filter filter,IntPtr security,out ulong id)
        {
            id=0;
            if (FailAddOn > 0 && --FailAddOn == 0) return 5;
            var session=engines[engine];
            if (session.TransactionRules.ContainsKey(filter.key)) return AlreadyExists;
            if(!session.Dynamic || filter.flags!=0) throw new Exception("Non-dynamic filter created");
            if(filter.weight.type!=1 || filter.weight.data.ToInt32()!=(filter.action.type==0x1001?1:14))
                throw new Exception("Filter weight changed");
            id=++filterCounter;
            var rule=new TestRule {Id=id,Owner=session.Dynamic?engine:IntPtr.Zero,Layer=filter.layer};
            if (filter.action.type==0x1002 && filter.count==1) {
                var condition=(Condition)Marshal.PtrToStructure(filter.conditions,typeof(Condition));
                if (condition.field==AppId && condition.match==0 && condition.value.type==12)
                    rule.SolePermitImage=appIds[condition.value.data];
            }
            var conditions=new List<Condition>();
            int stride=Marshal.SizeOf(typeof(Condition));
            for (int i=0;i<filter.count;i++)
                conditions.Add((Condition)Marshal.PtrToStructure(IntPtr.Add(filter.conditions,i*stride),typeof(Condition)));
            bool v4=filter.layer==V4;
            if (v4 || filter.layer==V6) {
                if (filter.action.type==0x1001 && conditions.Count==1 &&
                    conditions.Any(c=>c.field==Flags && c.match==8 && c.value.type==3 && c.value.data.ToInt64()==1))
                    rule.Slot=v4?1:2;
                var dhcpImage=Path.Combine(Environment.SystemDirectory,"svchost.exe");
                if (filter.action.type==0x1002 && conditions.Count==4 &&
                    conditions.Any(c=>c.field==AppId && c.match==0 && c.value.type==12 && appIds[c.value.data]==dhcpImage) &&
                    conditions.Any(c=>c.field==Protocol && c.match==0 && c.value.type==1 && c.value.data.ToInt64()==17) &&
                    conditions.Any(c=>c.field==LocalPort && c.match==0 && c.value.type==2 && c.value.data.ToInt64()==(v4?68:546)) &&
                    conditions.Any(c=>c.field==RemotePort && c.match==0 && c.value.type==2 && c.value.data.ToInt64()==(v4?67:547)))
                    rule.Slot=v4?3:4;
            }
            session.TransactionRules.Add(filter.key,rule);
            return 0;
        }
        static uint FwpmFilterDeleteByKey0(IntPtr engine,ref Guid key)
        {
            if(FailDeleteOn>0 && --FailDeleteOn==0) return 5;
            if(IgnoreDelete) return 0;
            return engines[engine].TransactionRules.Remove(key) ? 0 : MissingFilter;
        }
        static bool DnsFlushResolverCache() {FlushCount++;return true;}
    }

    internal static class TunRecoveryTests
    {
        static void Check(bool success,string message)
        {
            if (!success) throw new Exception(message);
        }
        static TunFence Transport()
        {
            return TunFence.OpenGlobalTransport(CoreImage);
        }
        static string CoreImage {get {return Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"stub-core.exe");}}
        static void Attach(GlobalTun session,string field,object value)
        {
            typeof(GlobalTun).GetField(field,BindingFlags.Instance|BindingFlags.NonPublic).SetValue(session,value);
        }
        static void Run(string name,Action action)
        {
            TunFence.TestReset();
            action();
            Check(TunFence.ForeignIntact,"Unrelated rule was removed");
            Check(TunFence.DynamicCount==0,"Dynamic permit leaked");
            Console.WriteLine("PASS "+name);
        }
        static void MustReject(Action operation)
        {
            try {operation();}
            catch(IOException) {return;}
            throw new Exception("Expected refusal");
        }
        static ulong[] Seed(int mask)
        {
            for (int i=0;i<4;i++) if ((mask & (1<<i))!=0) TunFence.TestSeed(i+1);
            return TunFence.TestIds();
        }
        static int Main()
        {
            Run("all 16 subsets of old IPv4/IPv6 blocks and DHCP permits are repaired idempotently",delegate {
                for(int mask=0;mask<16;mask++)
                {
                    TunFence.TestReset();
                    Seed(mask);
                    TunFence.ReleaseGlobal();
                    TunFence.ReleaseGlobal();
                    Check(TunFence.TestIds().All(id=>id==0),"Old entry remains");
                    Check(TunFence.FlushCount==(mask==0?0:1),"Unexpected DNS flush");
                    Check(TunFence.ForeignIntact,"Unrelated rule lost");
                }
            });
            Run("both startup and established filters disappear on normal close and process death",delegate {
                for(int state=0;state<4;state++)
                {
                    TunFence.TestReset();
                    var transport=Transport();
                    Check(TunFence.OnlyCoreCanReconnect(CoreImage),"Transport scope");
                    transport.BlockDirectTraffic();
                    for(int slot=1;slot<=4;slot++) Check(TunFence.DynamicSlots(slot)==1,"Missing dynamic rule");
                    Check(TunFence.TestIds().All(id=>id!=0) && TunFence.GlobalBlocked(),"Not discoverable");
                    if((state&1)!=0) transport.AllowTunnel(1234);
                    if((state&2)!=0) TunFence.SimulateOwnerDeath();
                    else
                    {
                        var session=new GlobalTun();
                        Attach(session,"physicalGuard",transport);
                        session.Dispose();
                        session.Dispose();
                    }
                    Check(!TunFence.GlobalBlocked() && TunFence.TestIds().All(id=>id==0),"Machine remained blocked");
                }
            });
            Run("every install and transaction failure rolls back the dynamic group",delegate {
                for(int failure=0;failure<=4;failure++)
                {
                    using(var transport=Transport())
                    {
                        TunFence.FailCommit=failure==0;
                        TunFence.FailAddOn=failure;
                        MustReject(transport.BlockDirectTraffic);
                        Check(TunFence.TestIds().All(id=>id==0),"Partial barrier leaked");
                    }
                }
            });
            Run("legacy cleanup is transactional and checks the committed result",delegate {
                for(int failure=0;failure<=4;failure++)
                {
                    TunFence.TestReset();
                    var inherited=Seed(15);
                    TunFence.FailCommit=failure==0;
                    TunFence.FailDeleteOn=failure;
                    MustReject(TunFence.ReleaseGlobal);
                    Check(TunFence.TestIds().SequenceEqual(inherited),"Partial cleanup committed");
                    TunFence.ReleaseGlobal();
                }
                Seed(15);
                TunFence.IgnoreDelete=true;
                MustReject(TunFence.ReleaseGlobal);
                Check(TunFence.FlushCount==1,"Unverified success reported");
            });
            Run("same-key wrong sublayer, active dynamic filters and concurrent owner are protected",delegate {
                var inherited=Seed(15);
                TunFence.WrongLayerOn=4;
                MustReject(TunFence.ReleaseGlobal);
                Check(TunFence.TestIds().SequenceEqual(inherited),"Foreign collision edited");
                TunFence.WrongLayerOn=0;
                using(TunFence.AcquireGlobalOwner())
                {
                    MustReject(delegate {using(TunFence.AcquireGlobalOwner()) {}});
                    MustReject(TunFence.ReleaseGlobal);
                    Check(TunFence.TestIds().SequenceEqual(inherited),"Live owner disturbed");
                }
                TunFence.ReleaseGlobal();
                using(var transport=Transport())
                {
                    transport.BlockDirectTraffic();
                    var active=TunFence.TestIds();
                    MustReject(TunFence.ReleaseGlobal);
                    Check(active.SequenceEqual(TunFence.TestIds()),"Active session edited");
                }
            });
            Run("session close removes all dynamic rules after an explicit delete fails",delegate {
                var transport=Transport();
                transport.BlockDirectTraffic();
                Check(transport.BlockIntact(),"Incomplete active guard");
                TunFence.FailDeleteOn=2;
                transport.CloseTransport();
                Check(TunFence.TestIds().All(i=>i==0),"Failed delete stranded a block");
            });
            Run("a teardown exception cannot strand the machine guard",delegate {
                var session=new GlobalTun();
                var transport=Transport();
                transport.BlockDirectTraffic();
                Attach(session,"physicalGuard",transport);
                var life=(CancellationTokenSource)typeof(GlobalTun).GetField("downloadLife",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(session);
                using(life.Token.Register(delegate {throw new InvalidOperationException("fixture teardown fault");}))
                {
                    bool caught=false;
                    try {session.Dispose();}
                    catch(AggregateException) {caught=true;}
                    Check(caught && !TunFence.GlobalBlocked(),"Cleanup interrupted");
                }
            });
            TunFence.TestReset();
            return 0;
        }
    }
}
