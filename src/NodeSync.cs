using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal enum NodeSyncStatus
    {
        Unbound, CacheUnavailable, NodeMissing, Ambiguous, Invalid, Unchanged, CurrentReachable,
        ProbeFailed, ExitUnknown, ExitChanged, Deferred, SaveFailed, Updated, Cancelled, SubscriptionUnavailable
    }

    internal sealed class NodeSyncResult
    {
        internal NodeSyncStatus Status;
        internal int OldPort, NewPort;
        internal long ElapsedMs;
        internal Settings Applied;
        internal ImportedNode Candidate;
    }

    internal sealed class NodeSync
    {
        private static readonly Regex StaticLabel = new Regex(
            @"(?<![0-9.])(?<ip>(?:[0-9]{1,3}\.){3}[0-9]{1,3})(?:-(?<port>[0-9]{1,5}))?\z",
            RegexOptions.CultureInvariant);
        private static readonly Uri ExitCheck = new Uri("https://www.cloudflare.com/cdn-cgi/trace");
        private readonly Func<Uri,CancellationToken,Task<RouteResult>> serviceProbe;
        private readonly Func<Uri,CancellationToken,Task<IPAddress>> exitProbe;

        internal NodeSync() : this(Route.ProbeAsync,ReadExitAsync) {}

        internal NodeSync(Func<Uri,CancellationToken,Task<RouteResult>> serviceProbe,
            Func<Uri,CancellationToken,Task<IPAddress>> exitProbe)
        {
            this.serviceProbe=serviceProbe; this.exitProbe=exitProbe;
        }

        private static int Port(string json)
        {
            return (int)new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(json)["port"];
        }

        private static bool TryIdentity(string name,int port,out string identity,out IPAddress exit)
        {
            identity=null; exit=null;
            var label=StaticLabel.Match(name);
            var suffix=label.Groups["port"];
            if(!label.Success || (suffix.Success && suffix.Value!=port.ToString(CultureInfo.InvariantCulture))) return false;
            if(!IPAddress.TryParse(label.Groups["ip"].Value,out exit) ||
                exit.ToString()!=label.Groups["ip"].Value || IPAddress.IsLoopback(exit) || exit.Equals(IPAddress.Any))
                return false;
            identity=suffix.Success ? name.Substring(0,suffix.Index-1) : name;
            return true;
        }

        internal static bool IsBound(Settings settings)
        {
            IPAddress exit; int port; string identity;
            return TryBoundIdentity(settings,out exit,out port,out identity);
        }

        internal static bool TryBoundIdentity(Settings settings,out IPAddress exit,out int port,out string identity)
        {
            exit=null; port=0; identity=null;
            if(settings.ClashProfileFile.Length==0 || settings.NodeJson.Length==0 ||
                !StaticLabel.IsMatch(settings.NodeName)) return false;
            try
            {
                port=Port(NodeImport.Validate(settings.NodeJson).Json);
                return TryIdentity(settings.NodeName,port,out identity,out exit);
            }
            catch(InvalidDataException) {return false;}
        }

        internal static bool IsTransportFailure(string stage,int status)
        {
            return stage=="local" || stage=="tunnel" || stage=="tls" || (stage=="service" && status==0);
        }

        private static ImportedNode FindCandidate(Settings settings,string directory,IList<ImportedNode> fetched,int? retiredPort,
            NodeSyncResult result,out IPAddress expectedExit)
        {
            result.Status=NodeSyncStatus.Unbound;
            expectedExit=null;
            if(!IsBound(settings)) return null;
            string saved=NodeImport.Validate(settings.NodeJson).Json, identity;
            result.OldPort=Port(saved);
            if(!TryIdentity(settings.NodeName,result.OldPort,out identity,out expectedExit)) return null;
            result.Status=NodeSyncStatus.CacheUnavailable;
            if(fetched==null)
            {
                var profile=ClashProfiles.Find(directory,settings.ClashProfileFile);
                if(profile==null) return null;
                fetched=NodeImport.Read(profile.Path);
            }
            var nodes=fetched.Where(node=>node.Name==identity ||
                (node.Name.StartsWith(identity+"-",StringComparison.Ordinal) && StaticLabel.IsMatch(node.Name))).ToArray();
            if(nodes.Length!=1)
            {
                result.Status=nodes.Length==0 ? NodeSyncStatus.NodeMissing : NodeSyncStatus.Ambiguous;
                return null;
            }
            var candidate=nodes[0];
            result.Status=NodeSyncStatus.Invalid;
            if(candidate.Json==null) return null;
            result.NewPort=Port(candidate.Json);
            string found; IPAddress exit;
            if(!TryIdentity(candidate.Name,result.NewPort,out found,out exit) || found!=identity || !expectedExit.Equals(exit))
                return null;
            result.Candidate=candidate;
            if(candidate.Json==saved || result.NewPort==retiredPort)
            {
                result.Status=NodeSyncStatus.Unchanged;
                return null;
            }
            return candidate;
        }

        internal async Task<NodeSyncResult> Run(Settings settings,string root,string directory,
            IList<PreparedLine.CoreChange> active, bool requireFailure,Action onChecking,CancellationToken token,
            IList<ImportedNode> fetched=null,int? retiredPort=null)
        {
            var clock=Stopwatch.StartNew();
            var result=new NodeSyncResult();
            var staged=new List<ClashCore>();
            bool adopted=false;
            try
            {
                IPAddress expectedExit=null;
                var candidate=await Task.Run(()=>FindCandidate(settings,directory,fetched,retiredPort,result,out expectedExit),token);
                if(candidate==null) return result;
                result.Status=NodeSyncStatus.ProbeFailed;
                if(requireFailure)
                {
                    var check=await InspectCurrent(settings,root,token);
                    if(check.Success || !IsTransportFailure(check.Stage,check.StatusCode))
                    {
                        result.Status=NodeSyncStatus.CurrentReachable;
                        return result;
                    }
                }
                token.ThrowIfCancellationRequested();
                onChecking();
                var changes=new List<PreparedLine.CoreChange>();
                for(int i=0;i<Math.Max(1,active.Count);i++)
                {
                    result.Status=NodeSyncStatus.ProbeFailed;
                    var core=await Task.Run(()=>ClashCore.Start(candidate.Json,root),token);
                    staged.Add(core);
                    token.ThrowIfCancellationRequested();
                    using(var diagnostic=OwnRelay(core.Endpoint))
                    {
                        var check=await serviceProbe(diagnostic.Endpoint,token);
                        token.ThrowIfCancellationRequested();
                        if(!check.Success) return result;
                        result.Status=NodeSyncStatus.ExitUnknown;
                        var exit=await exitProbe(diagnostic.Endpoint,token);
                        token.ThrowIfCancellationRequested();
                        if(exit==null) return result;
                        if(!expectedExit.Equals(exit))
                        {result.Status=NodeSyncStatus.ExitChanged; return result;}
                    }
                    if(i<active.Count)
                    {
                        var old=active[i];
                        changes.Add(new PreparedLine.CoreChange(old.Line,old.Relay,old.Expected,core));
                    }
                }
                var next=new Settings {NodeJson=candidate.Json,NodeName=candidate.Name,ClashProfileFile=settings.ClashProfileFile,
                    Address=settings.Address,Executable=settings.Executable,UseRegularData=settings.UseRegularData,AllowUnproxied=settings.AllowUnproxied};
                token.ThrowIfCancellationRequested();
                result.Status=NodeSyncStatus.SaveFailed;
                var disk=Settings.Read(root,settings.UseRegularData);
                if(!SameSettings(settings,disk)) {result.Status=NodeSyncStatus.Deferred; return result;}
                if(!PreparedLine.TryReplaceCores(changes,()=>next.Save(root)))
                {result.Status=NodeSyncStatus.Deferred; return result;}
                adopted=changes.Count!=0;
                result.Applied=next;
                result.Status=NodeSyncStatus.Updated;
                return result;
            }
            catch(OperationCanceledException) {result.Status=NodeSyncStatus.Cancelled; return result;}
            catch(IOException) {return result;}
            catch(InvalidDataException) {return result;}
            catch(UnauthorizedAccessException) {return result;}
            catch(InvalidOperationException) {return result;}
            catch(FormatException) {return result;}
            catch(System.Xml.XmlException) {return result;}
            catch(System.Security.Cryptography.CryptographicException) {return result;}
            catch(System.ComponentModel.Win32Exception) {return result;}
            finally
            {
                if(!adopted) foreach(var core in staged) core.Dispose();
                result.ElapsedMs=clock.ElapsedMilliseconds;
            }
        }

        internal async Task<RouteResult> InspectCurrent(Settings settings,string root,CancellationToken token)
        {
            using(var existing=await PreparedLine.Open(settings,root,token))
            using(var diagnostic=OwnRelay(existing.Upstream))
            {
                var result=await serviceProbe(diagnostic.Endpoint,token);
                token.ThrowIfCancellationRequested();
                return result;
            }
        }

        private static bool SameSettings(Settings expected,Settings disk)
        {
            return expected.NodeJson==disk.NodeJson && expected.NodeName==disk.NodeName &&
                expected.ClashProfileFile==disk.ClashProfileFile && expected.Address==disk.Address &&
                expected.Executable==disk.Executable && expected.UseRegularData==disk.UseRegularData && expected.AllowUnproxied==disk.AllowUnproxied;
        }

        private static Relay OwnRelay(Upstream upstream)
        {
            int pid;
            using(var self=Process.GetCurrentProcess()) pid=self.Id;
            return new Relay(upstream,client=>client==pid);
        }

        internal static async Task<IPAddress> ReadExitAsync(Uri relay,CancellationToken token)
        {
            var request=(HttpWebRequest)WebRequest.Create(ExitCheck);
            request.Proxy=new WebProxy(relay,false);
            request.AllowAutoRedirect=false;
            request.MaximumResponseHeadersLength=16;
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(deadline.Token.Register(request.Abort))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    using(var response=(HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    {
                        if(response.StatusCode!=HttpStatusCode.OK || response.ContentLength>4096) return null;
                        using(var reader=new StreamReader(response.GetResponseStream()))
                        {
                            var buffer=new char[4097];
                            int length=0, read;
                            while(length<buffer.Length &&
                                  (read=await reader.ReadAsync(buffer,length,buffer.Length-length).ConfigureAwait(false))!=0)
                                length+=read;
                            if(length==buffer.Length || deadline.IsCancellationRequested) return null;
                            string[] rows=new String(buffer,0,length).Split('\n')
                                .Where(line=>line.StartsWith("ip=",StringComparison.Ordinal)).ToArray();
                            IPAddress address;
                            return rows.Length==1 && IPAddress.TryParse(rows[0].Substring(3).TrimEnd('\r'),out address) ? address : null;
                        }
                    }
                }
                catch(WebException error) {if(error.Response!=null) error.Response.Dispose(); return null;}
                catch(IOException) {return null;}
            }
        }
    }
}
