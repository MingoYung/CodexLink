using System;
using System.IO;
using System.Threading;

namespace CodexLink
{
    internal static class FoldDeskDirect
    {
        [MTAThread]
        static int Main(string[] args)
        {
            if(args.Length!=0)return 2;
            FoldDeskRoute route=null;
            FoldDeskSignalBroker signal=null;
            try
            {
                string consent=FoldDeskMemory.Read();
                Guid adapter=FoldDeskMemory.Adapter(consent);
                if(adapter==Guid.Empty)return 0;
                using(var active=new EventWaitHandle(false,EventResetMode.ManualReset,FoldDeskMemory.StatusName))
                using(var changed=new EventWaitHandle(false,EventResetMode.ManualReset,FoldDeskMemory.StatusName+".ReleaseChanged"))
                {
                    DateTime retry=DateTime.MinValue;
                    DateTime signalRetry=DateTime.MinValue;
                    while(String.Equals(FoldDeskMemory.Read(),consent,StringComparison.Ordinal))
                    {
                        try
                        {
                            if(!TunFence.GlobalBlocked())
                            {
                                if(signal!=null){signal.Dispose();signal=null;}
                                if(route!=null){route.Dispose();route=null;}
                                active.Reset();changed.Reset();retry=DateTime.MinValue;
                            }
                            else if(route!=null || DateTime.UtcNow>=retry)
                            {
                                if(route==null)route=FoldDeskRoute.VerifyPinned(adapter,consent.Substring(37));
                                if(!String.Equals(FoldDeskMemory.Read(),consent,StringComparison.Ordinal))break;
                                route.SetProtection(true);
                                changed.Reset();active.Set();
                                if(signal==null && FoldDeskRoute.SignalCapable(route.VerifiedDigest) && DateTime.UtcNow>=signalRetry)
                                {
                                    try{signal=FoldDeskSignalBroker.Start(route,consent);}
                                    catch(Exception){signalRetry=DateTime.UtcNow.AddSeconds(5);}
                                }
                            }
                        }
                        catch(Exception ex)
                        {
                            if(signal!=null){signal.Dispose();signal=null;}
                            if(route!=null){route.Dispose();route=null;}
                            active.Reset();
                            if(ex is InvalidDataException)changed.Set();else changed.Reset();
                            retry=DateTime.UtcNow.AddSeconds(ex is InvalidDataException?60:5);
                        }
                        Thread.Sleep(750);
                    }
                    if(route!=null){route.Dispose();route=null;}
                    active.Reset();
                }
                return 0;
            }
            catch(Exception){return 1;}
            finally{if(signal!=null)signal.Dispose();if(route!=null)route.Dispose();}
        }
    }
}
