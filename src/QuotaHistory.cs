using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class QuotaHistory
    {
        private readonly object gate = new object();
        private readonly Dictionary<string,PlanUsage> latest = new Dictionary<string,PlanUsage>();
        private readonly Dictionary<string,Task<PlanUsage>> pending = new Dictionary<string,Task<PlanUsage>>();

        private static string CacheFile(string root,ClashProfile profile)
        {
            return Path.Combine(root,"traffic",profile.UsageKey+".txt");
        }

        internal bool IsRefreshing(ClashProfile profile)
        {
            lock(gate) return profile!=null && profile.CanRefresh && pending.ContainsKey(profile.UsageKey);
        }

        internal PlanUsage Last(string root,ClashProfile profile)
        {
            if(profile==null || !profile.CanRefresh) return null;
            lock(gate)
            {
                PlanUsage value;
                if(latest.TryGetValue(profile.UsageKey,out value)) return value;
                string path=CacheFile(root,profile);
                try
                {
                    var info=new FileInfo(path);
                    if(!info.Exists || info.Length>256) return null;
                    string[] parts=File.ReadAllLines(path,Encoding.ASCII);
                    long ticks;
                    if(parts.Length!=5 || !Int64.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out ticks) ||
                        ticks<=0 || ticks>DateTime.MaxValue.Ticks) return null;
                    value=PlanUsage.Parse(parts[1],parts[2],parts[3],parts[4],new DateTimeOffset(ticks,TimeSpan.Zero));
                    if(value!=null) latest[profile.UsageKey]=value;
                    return value;
                }
                catch(IOException) { return null; }
                catch(UnauthorizedAccessException) { return null; }
            }
        }

        internal void Record(string root,ClashProfile profile,PlanUsage usage)
        {
            if(profile==null || !profile.CanRefresh || usage==null) return;
            lock(gate)
            {
                var old=Last(root,profile);
                if(old!=null && old.Updated>usage.Updated && old.Updated<=DateTimeOffset.UtcNow) return;
                latest[profile.UsageKey]=usage;
                string path=CacheFile(root,profile);
                string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var numbers=new[]{usage.Updated.UtcDateTime.Ticks,usage.Upload,usage.Download,usage.Total,
                        usage.Expires.HasValue ? usage.Expires.Value.ToUnixTimeSeconds() : 0L};
                    File.WriteAllLines(temp,Array.ConvertAll(numbers,n=>n.ToString(CultureInfo.InvariantCulture)),Encoding.ASCII);
                    if(File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
                }
                catch(IOException) { }
                catch(UnauthorizedAccessException) { }
                finally
                {
                    try { if(File.Exists(temp)) File.Delete(temp); }
                    catch(IOException) { } catch(UnauthorizedAccessException) { }
                }
            }
        }

        internal Task<PlanUsage> Refresh(string root,ClashProfile profile,Func<Task<PlanUsage>> fetch,CancellationToken stop)
        {
            lock(gate)
            {
                Task<PlanUsage> active;
                if(pending.TryGetValue(profile.UsageKey,out active)) return active;
                var task=Task.Run(async delegate {
                    try
                    {
                        stop.ThrowIfCancellationRequested();
                        var usage=await fetch().ConfigureAwait(false);
                        stop.ThrowIfCancellationRequested();
                        Record(root,profile,usage);
                        return Last(root,profile);
                    }
                    finally { lock(gate) pending.Remove(profile.UsageKey); }
                });
                pending.Add(profile.UsageKey,task);
                return task;
            }
        }
    }
}
