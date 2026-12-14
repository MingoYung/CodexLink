using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal sealed class AntigravityLanguage : IDisposable
    {
        private const string World = "CodexLinkDisplayLanguage";
        private const string Binding = "__codexLinkSelectDisplayLanguage";
        private const string SupportedVersion = "2.37.0";
        private readonly BrowserPipe pipe;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly string preference;
        private readonly string script;
        private readonly Dictionary<string,object> vocabulary;
        private string attachedSession;
        private Uri attachedPage;
        private int bindingContext;
        private Task attachWorker;
        private int disposed;

        private AntigravityLanguage(string profile)
        {
            preference = Path.Combine(Path.GetDirectoryName(profile),"display-language.txt");
            script = Resource("AntigravityLanguage.js");
            vocabulary = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(Resource("AntigravityLanguage.json"));
            pipe = new BrowserPipe();
            pipe.Event += OnBrowserEvent;
        }

        internal static ManagedSession TryStart(string image,string arguments,string profile,
            IDictionary<string,string> environment)
        {
            AntigravityLanguage localization = null;
            ManagedSession job = null;
            bool started = false;
            try
            {
                if (FileVersionInfo.GetVersionInfo(image).FileVersion != SupportedVersion ||
                    !BrowserApp.IsKnownAntigravityBundle(image)) return null;

                localization = new AntigravityLanguage(profile);
                job = localization.pipe.Launch(image,arguments,Path.GetDirectoryName(image),environment);
                job.KeepUntilExit(localization);
                var token = localization.lifetime.Token;
                var server = Path.Combine(Path.GetDirectoryName(image),"resources","bin","language_server.exe");
                localization.attachWorker = Task.Run(() => localization.Attach(job,profile,server,token));
                started = true;
                return job;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (Win32Exception) { }
            catch (ArgumentException) { }
            finally
            {
                if (!started)
                {
                    if (job != null) job.Dispose();
                    else if (localization != null) localization.Dispose();
                }
            }
            return null;
        }

        private static string Resource(string name)
        {
            using (var stream = typeof(AntigravityLanguage).Assembly.GetManifestResourceStream(name))
            {
                if (stream == null) throw new IOException("缺少 Antigravity 界面语言资源。");
                using (var reader = new StreamReader(stream,Encoding.UTF8)) return reader.ReadToEnd();
            }
        }

        private async Task Attach(ManagedSession job,string profile,string languageServer,CancellationToken token)
        {
            try
            {
                while (job.IsRootRunning && !token.IsCancellationRequested)
                {
                    if (AntigravityWindow.Find(job,profile) != IntPtr.Zero)
                    {
                        var reply = await pipe.Call("Target.getTargets",null).ConfigureAwait(false);
                        object rows;
                        if (reply != null && reply.TryGetValue("targetInfos",out rows) && rows is IEnumerable)
                        {
                            var targets = ((IEnumerable)rows).OfType<Dictionary<string,object>>()
                                .Select(info => new { Id = BrowserPipe.Text(info,"targetId"), Page = WorkbenchAddress(info) })
                                .Where(item => item.Page != null && !String.IsNullOrEmpty(item.Id) &&
                                    OwnsLocalOrigin(job,item.Page,languageServer)).Take(2).ToArray();
                            if (targets.Length == 1)
                            {
                                await Track(job,profile,targets[0].Id,targets[0].Page,token).ConfigureAwait(false);
                                return;
                            }
                        }
                    }
                    await Task.Delay(800,token).ConfigureAwait(false);
                }
            }
            // Keep the pipe owned by the job. Closing an Electron debugging pipe can close its window.
            catch (IOException error) { Trace.WriteLine(error.GetType().Name); }
            catch (InvalidOperationException error) { Trace.WriteLine(error.GetType().Name); }
            catch (Win32Exception error) { Trace.WriteLine(error.GetType().Name); }
            catch (OperationCanceledException) { }
            catch (ArgumentException error) { Trace.WriteLine(error.GetType().Name); }
        }

        internal static Uri WorkbenchAddress(Dictionary<string,object> info)
        {
            string title = BrowserPipe.Text(info,"title");
            Uri page;
            if (BrowserPipe.Text(info,"type") != "page" || String.IsNullOrEmpty(title) ||
                (title != "Antigravity" && !title.EndsWith(" - Antigravity",StringComparison.Ordinal)) ||
                !Uri.TryCreate(BrowserPipe.Text(info,"url"),UriKind.Absolute,out page) ||
                page.Scheme != Uri.UriSchemeHttps || page.Host != "127.0.0.1" ||
                page.IsDefaultPort || page.UserInfo.Length != 0 || !IsWorkbenchPath(page.AbsolutePath))
                return null;
            return new Uri(page.GetLeftPart(UriPartial.Path));
        }

        private static bool IsWorkbenchPath(string path)
        {
            return path == "/" || path == "/onboarding";
        }

        private static bool OwnsLocalOrigin(ManagedSession job,Uri origin,string languageServer)
        {
            int owner = SocketOwner.LoopbackListener(origin.Port);
            return owner != 0 && (owner == job.RootProcessId || job.Members().Any(member =>
                member.ProcessId == owner && String.Equals(member.Path,languageServer,StringComparison.OrdinalIgnoreCase)));
        }

        private async Task Track(ManagedSession job,string profile,string target,Uri page,CancellationToken token)
        {
            var attached = await pipe.Call("Target.attachToTarget",new {targetId=target,flatten=true}).ConfigureAwait(false);
            var session = BrowserPipe.Text(attached,"sessionId");
            if (String.IsNullOrEmpty(session) || token.IsCancellationRequested) return;
            attachedPage = page;
            Volatile.Write(ref attachedSession,session);

            while (job.IsRootRunning && !token.IsCancellationRequested)
            {
                if (AntigravityWindow.Find(job,profile) != IntPtr.Zero && !await IsMounted(session).ConfigureAwait(false))
                {
                    // A refresh can replace the renderer while keeping the original window and profile.
                    Volatile.Write(ref bindingContext,0);
                    try { await BindMainFrame(session).ConfigureAwait(false); }
                    catch (IOException) { }
                }
                await Task.Delay(1600,token).ConfigureAwait(false);
            }
        }

        private async Task<bool> IsMounted(string session)
        {
            int contextId = Volatile.Read(ref bindingContext);
            if (contextId == 0) return false;
            try
            {
                var state = await pipe.Call("Runtime.evaluate",new {
                    expression="Boolean(window.__codexLinkLanguageRuntime)", contextId, returnByValue=true
                },session).ConfigureAwait(false);
                object value;
                var result = BrowserPipe.Object(state,"result");
                return result != null && result.TryGetValue("value",out value) && Equals(value,true);
            }
            catch (IOException) { return false; }
        }

        private async Task BindMainFrame(string session)
        {
            var tree = await pipe.Call("Page.getFrameTree",null,session).ConfigureAwait(false);
            var frame = BrowserPipe.Object(BrowserPipe.Object(tree,"frameTree"),"frame");
            string origin = attachedPage.GetLeftPart(UriPartial.Authority);
            Uri url;
            if (!Uri.TryCreate(BrowserPipe.Text(frame,"url"),UriKind.Absolute,out url) ||
                url.UserInfo.Length != 0 || url.GetLeftPart(UriPartial.Authority) != origin ||
                !IsWorkbenchPath(url.AbsolutePath)) return;
            var context = await pipe.Call("Page.createIsolatedWorld",new {
                frameId=BrowserPipe.Text(frame,"id"), worldName=World
            },session).ConfigureAwait(false);
            object value;
            if (context == null || !context.TryGetValue("executionContextId",out value) || !(value is int)) return;
            int contextId = (int)value;
            await pipe.Call("Runtime.addBinding",new {name=Binding,executionContextId=contextId},session).ConfigureAwait(false);
            Volatile.Write(ref bindingContext,contextId);

            // Queue only this fixed script in the main frame's isolated world.
            var config = new {origin,path=url.AbsolutePath,language=ReadLanguage(),vocabulary};
            string expression = script + "\nwindow.__codexLinkLanguageMount(" +
                new JavaScriptSerializer().Serialize(config) + ");";
            await pipe.Call("Runtime.evaluate",new {expression,contextId},session).ConfigureAwait(false);
        }

        private string ReadLanguage()
        {
            try
            {
                var file = new FileInfo(preference);
                if (file.Exists && file.Length <= 8 && (file.Attributes&FileAttributes.ReparsePoint) == 0 &&
                    File.ReadAllText(preference).Trim() == "en") return "en";
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "zh-CN";
        }

        private void OnBrowserEvent(string method,string session,Dictionary<string,object> data)
        {
            object context;
            if (method != "Runtime.bindingCalled" || session == null || session != Volatile.Read(ref attachedSession) ||
                BrowserPipe.Text(data,"name") != Binding ||
                !data.TryGetValue("executionContextId",out context) || !Equals(context,Volatile.Read(ref bindingContext))) return;
            string value = BrowserPipe.Text(data,"payload");
            if (value != "en" && value != "zh-CN") return;

            string stage = preference + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if ((File.GetAttributes(Path.GetDirectoryName(preference))&FileAttributes.ReparsePoint) != 0 ||
                    (File.Exists(preference) && (File.GetAttributes(preference)&FileAttributes.ReparsePoint) != 0)) return;
                try
                {
                    File.WriteAllText(stage,value,new UTF8Encoding(false));
                    if (File.Exists(preference)) File.Replace(stage,preference,null);
                    else File.Move(stage,preference);
                }
                finally { if (File.Exists(stage)) File.Delete(stage); }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            // Disposal of an owned resource follows termination of its process group.
            if (Interlocked.Exchange(ref disposed,1) != 0) return;
            lifetime.Cancel();
            pipe.Event -= OnBrowserEvent;
            pipe.Dispose();
            if (attachWorker == null) lifetime.Dispose();
            else attachWorker.ContinueWith(task => lifetime.Dispose(),TaskScheduler.Default);
        }
    }
}
