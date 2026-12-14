using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class PreparedLine : IDisposable
    {
        private static readonly object replacementGate=new object();
        private bool disposed;
        private IDisposable protection;
        public Upstream Upstream { get; private set; }
        public ClashCore Core { get; private set; }

        public static async Task<PreparedLine> Open(Settings settings, string root, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!settings.HasRoute) throw new InvalidOperationException("请先导入独立节点，或在连接设置中填写上游代理。");
            if(settings.NodeJson.Length == 0) return new PreparedLine { Upstream = Upstream.Parse(settings.Address) };
            var core = await Task.Run(delegate
            {
                var verified = NodeImport.Validate(settings.NodeJson);
                return ClashCore.Start(verified.Json,root);
            });
            try
            {
                token.ThrowIfCancellationRequested();
                return new PreparedLine { Core = core, Upstream = core.Endpoint };
            }
            catch { core.Dispose(); throw; }
        }

        internal static PreparedLine Borrow(Upstream route,IDisposable protection=null)
        {
            if(route==null) throw new ArgumentNullException("route");
            return new PreparedLine { Upstream=route, protection=protection };
        }

        internal bool TryReplaceCore(Relay relay,ClashCore expected,ClashCore candidate)
        {
            return TryReplaceCores(new[]{new CoreChange(this,relay,expected,candidate)},delegate {});
        }

        internal sealed class CoreChange
        {
            internal readonly PreparedLine Line;
            internal readonly Relay Relay;
            internal readonly ClashCore Expected, Candidate;

            internal CoreChange(PreparedLine line,Relay relay,ClashCore expected,ClashCore candidate)
            { Line=line; Relay=relay; Expected=expected; Candidate=candidate; }
        }

        internal static bool TryReplaceCores(IList<CoreChange> changes,Action persist)
        {
            lock(replacementGate)
            {
                if(changes.Any(change=>change.Line.disposed || change.Expected==null ||
                    change.Line.Core!=change.Expected || !change.Candidate.IsRunning)) return false;
                var routes=changes.Select(change=>new Relay.Replacement(change.Relay,change.Expected.Endpoint,
                    change.Candidate.Endpoint,change.Expected.Dispose)).ToArray();
                return Relay.TryReplaceAll(routes,delegate
                {
                    persist();
                    foreach(var change in changes)
                    {
                        change.Line.Core=change.Candidate;
                        change.Line.Upstream=change.Candidate.Endpoint;
                    }
                });
            }
        }

        public void Dispose()
        {
            lock(replacementGate)
            {
                if(disposed) return;
                disposed=true;
            }
            if(Core!=null) Core.Dispose();
            if(protection!=null) protection.Dispose();
        }
    }
}
