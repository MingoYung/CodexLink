using System;
using System.Diagnostics;

namespace CodexLink
{
    // The transfer writes only counters. UI and command clients sample at their own cadence.
    internal sealed class DownloadMeter : IProgress<string>
    {
        internal sealed class Reading
        {
            internal string Stage,Message,Route,Sha256;
            internal long Bytes,Total;
            internal double Rate;
            internal bool Verified;
            internal double? Percent
            {
                get
                {
                    if(Stage=="complete")return 100;
                    if(Total<=0)return null;
                    return Math.Min(99.9,Math.Floor(Bytes*1000d/Total)/10);
                }
            }
            internal long? SecondsLeft
            {
                get {return Stage=="transfer" && Total>Bytes && Rate>0 ?
                    (long?)Math.Ceiling((Total-Bytes)/Rate):null;}
            }
        }

        readonly Stopwatch watch=new Stopwatch();
        readonly object gate=new object();
        long bytes,total=-1,lastBytes;
        double lastTick,speed,average;
        string stage="preparing",message="正在准备下载…",route,digest;
        bool verified;

        public void Report(string text){lock(gate) message=text;}
        internal void Connecting(bool mirror)
        {
            lock(gate){
                stage="connecting";route=mirror?"mirror":"origin";
                bytes=lastBytes=0;total=-1;lastTick=speed=average=0;
                verified=false;digest=null;watch.Reset();
            }
        }
        internal void Start(long length)
        {
            lock(gate){stage="transfer";total=length;watch.Restart();}
        }
        internal void Advance(long value){lock(gate) bytes=value;}
        internal void Verify()
        {
            lock(gate){
                watch.Stop();average=bytes/Math.Max(0.001,watch.Elapsed.TotalSeconds);
                stage="verifying";message="正在检查文件完整性…";
            }
        }
        internal void Saving(string sha,bool checkedDigest)
        {
            lock(gate){
                digest=sha;verified=checkedDigest;stage="saving";message="正在保存文件…";
            }
        }
        internal void Published(){lock(gate)stage="complete";}
        internal Reading Sample()
        {
            lock(gate)
            {
                if(watch.IsRunning) {
                    double elapsed=watch.Elapsed.TotalSeconds,delta=elapsed-lastTick;
                    if(delta>=0.2) {
                        double recent=(bytes-lastBytes)/delta;
                        speed=lastTick==0 || recent==0 || speed==0 ? recent : speed*0.55+recent*0.45;
                        lastBytes=bytes;lastTick=elapsed;
                    }
                }
                return new Reading{Stage=stage,Message=message,Bytes=bytes,Total=total,Rate=watch.IsRunning?speed:average,
                    Route=route,Sha256=digest,Verified=verified};
            }
        }
    }
}
