using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace CodexLink
{
    public sealed class RepairAiSettings
    {
        public string BaseUrl { get; private set; }
        public string Model { get; private set; }
        internal string Key { get; private set; }
        internal string BackupProxy { get; private set; }
        public bool HasBackupProxy { get { return BackupProxy.Length>0; } }
        public string BackupProxyLabel { get { return HasBackupProxy ? Upstream.Parse(BackupProxy).Label : ""; } }
        public bool AutoAsk { get; private set; }
        public bool AutoRepair { get; private set; }
        public bool UsesVault { get; private set; }
        public bool HasKey { get { return Key.Length > 0; } }
        public bool IsConfigured { get { return UsesVault || (BaseUrl.Length > 0 && Model.Length > 0); } }
        static readonly object SaveLock = new object();
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false,true);
        private RepairAiSettings() { BaseUrl = Model = Key = BackupProxy = ""; }

        static string NormalizeBase(string value)
        {
            Uri uri;
            if (String.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Contains("\\")
                || value.Any(Char.IsControl) || !Uri.TryCreate(value.Trim(),UriKind.Absolute,out uri)
                || String.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Query.Length != 0
                || uri.Fragment.Length != 0 || uri.Port < 1)
                throw new ArgumentException("请输入有效的 API Base，地址中不能包含凭据、查询参数或片段。");
            IPAddress addr;
            bool numericLoopback = IPAddress.TryParse(uri.Host.Trim('[',']'),out addr) && IPAddress.IsLoopback(addr);
            if (!(uri.Scheme=="https" || (uri.Scheme=="http" && numericLoopback)))
                throw new ArgumentException("远程 API Base 需要 HTTPS。本机服务可使用数字回环地址和 HTTP。");
            if (uri.AbsolutePath.TrimEnd('/').EndsWith("/chat/completions",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请填写 API Base（通常以 /v1 结尾），省略 /chat/completions。");
            return uri.AbsoluteUri.TrimEnd('/');
        }

        static RepairAiSettings Create(string url,string model,string key,string backup,bool autoAsk)
        {
            string endpoint = NormalizeBase(url);
            string name = (model ?? "").Trim();
            if (!Regex.IsMatch(name,@"\A[a-zA-Z0-9][a-zA-Z0-9_:./-]{0,159}\z"))
                throw new ArgumentException("请输入服务商提供的模型标识。");
            string token = key ?? "";
            if (token.Length > 4096 || token.Any(ch => ch < 33 || ch > 126))
                throw new ArgumentException("API Key 格式有误，请检查空格、换行和长度。");
            if (token.Length > 0 && (name == token || (token.Length >= 8 && (name.Contains(token) || endpoint.Contains(token)))))
                throw new ArgumentException("请将 API Key 单独填写在密钥栏。");
            string proxy=(backup ?? "").Trim();
            if (proxy.Length>0) Upstream.Parse(proxy);
            return new RepairAiSettings { BaseUrl=endpoint, Model=name, Key=token, BackupProxy=proxy, AutoAsk=autoAsk };
        }

        public static RepairAiSettings Load(string root,out string warning)
        {
            warning = "";
            string file = Path.Combine(root,"repair-settings.xml");
            if (!File.Exists(file)) return new RepairAiSettings();
            try
            {
                var options = new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=65536 };
                XElement doc;
                using (var input = XmlReader.Create(file, options)) doc = XElement.Load(input);
                if (doc.Name != "repairSettings" || (string)doc.Attribute("version") != "1") throw new FormatException();
                byte[] cipher = Convert.FromBase64String((string)doc.Element("protected") ?? "");
                byte[] clear = ProtectedData.Unprotect(cipher,null,DataProtectionScope.CurrentUser);
                try
                {
                    var values = new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(Utf8.GetString(clear));
                    string backup,auto,provider,repair;
                    values.TryGetValue("backupProxy",out backup);
                    bool useVault = values.TryGetValue("provider",out provider) && provider=="luma-deepseek";
                    bool autoAsk = values.TryGetValue("autoAsk",out auto) && auto=="true";
                    var settings = useVault && values["base"]=="" ? new RepairAiSettings() :
                        Create(values["base"],values["model"],values["key"],backup,autoAsk);
                    settings.UsesVault = useVault; settings.AutoAsk = autoAsk;
                    settings.AutoRepair = autoAsk && values.TryGetValue("autoRepair",out repair) && repair=="true";
                    return settings;
                }
                finally { Array.Clear(clear,0,clear.Length); }
            }
            catch(Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException || e is CryptographicException
                    || e is XmlException || e is FormatException || e is ArgumentException
                    || e is InvalidOperationException || e is KeyNotFoundException || e is NullReferenceException)) throw;
                warning = "AI 服务设置无法读取。重新填写并保存即可恢复。";
                return new RepairAiSettings();
            }
        }

        public static RepairAiSettings Save(string root,string baseUrl,string model,string newKey,
            string backupProxyDraft=null,bool autoAsk=false,bool forgetKey=false,bool? autoRepair=null)
        {
            lock(SaveLock)
            {
                string warning, normalized = NormalizeBase(baseUrl);
                var previous = Load(root,out warning);
                string key = (!forgetKey && String.IsNullOrEmpty(newKey) && previous.BaseUrl == normalized)
                    ? previous.Key : newKey;
                var next = Create(normalized,model,key,backupProxyDraft ?? previous.BackupProxy,autoAsk);
                next.AutoRepair = autoAsk && (autoRepair ?? previous.AutoRepair);
                return Persist(root,next);
            }
        }

        public static RepairAiSettings SaveVault(string root,bool autoAsk,bool? autoRepair=null)
        {
            lock (SaveLock)
            {
                string warning;
                var next = Load(root,out warning);
                if (warning.Length != 0) throw new InvalidDataException(warning);
                next.UsesVault = true; next.AutoAsk = autoAsk;
                next.AutoRepair = autoAsk && (autoRepair ?? next.AutoRepair);
                return Persist(root,next);
            }
        }

        static RepairAiSettings Persist(string root,RepairAiSettings next)
        {
            byte[] clear = Utf8.GetBytes(new JavaScriptSerializer().Serialize(new Dictionary<string,string> {
                {"base",next.BaseUrl},{"model",next.Model},{"key",next.Key},{"backupProxy",next.BackupProxy},
                {"autoAsk",next.AutoAsk?"true":"false"},{"autoRepair",next.AutoRepair?"true":"false"},{"provider",next.UsesVault?"luma-deepseek":"custom"}
            }));
            byte[] cipher;
            try { cipher = ProtectedData.Protect(clear,null,DataProtectionScope.CurrentUser); }
            finally { Array.Clear(clear,0,clear.Length); }
            Directory.CreateDirectory(root);
            string dest=Path.Combine(root,"repair-settings.xml"), tmp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                new XElement("repairSettings",new XAttribute("version",1),
                    new XElement("protected",Convert.ToBase64String(cipher))).Save(tmp);
                if(File.Exists(dest)) File.Replace(tmp,dest,null); else File.Move(tmp,dest);
            }
            finally { if(File.Exists(tmp)) File.Delete(tmp); }
            return next;
        }
    }

    public sealed class RepairDiagnostic
    {
        public string Stage, Outcome, RouteKind, CoreState, SessionState, LocalAction;
        static string Pick(string value,string allowed)
        {
            return allowed.Split(' ').Contains(value,StringComparer.Ordinal) ? value : "unknown";
        }
        internal object SafeFields()
        {
            return new {
                stage=Pick(Stage,"configuration local tunnel tls service model launch exit"),
                outcome=Pick(Outcome,"success unreachable refused timeout auth_required forbidden rate_limited server_error invalid_response cancelled missing failed"),
                route_kind=Pick(RouteKind,"http socks5 node"),
                core=Pick(CoreState,"running stopped not_used failed"),
                session=Pick(SessionState,"running stopped"),
                local_action=Pick(LocalAction,"retest restart_core reset_core_cache edit_route check_login none")
            };
        }
    }

    public sealed class RepairAdvice
    {
        public string Summary { get; internal set; }
        public string Action { get; internal set; }
    }

    public sealed class RepairAiException : InvalidOperationException
    {
        public string Kind { get; private set; }
        internal RepairAiException(string kind,string message) : base(message) { Kind=kind; }
    }

    public static class RepairAi
    {
        const int MaxBytes = 64*1024;
        const string Actions = "retest restart_core reset_core_cache edit_route check_login none";
        internal const string Instruction = "为 Windows 专线助手选择维修动作，用中文简述依据。local_action 是本机诊断给出的动作。"
            + "本机定位到 restart_core 或 reset_core_cache 时优先选对应动作。匿名探测成功不代表账号异常。unknown 表示未知。"
            + "只返回一个 JSON 对象，恰有 summary 和 action 两个字段。summary 为单行纯文本，不含命令、链接或凭据。"
            + "action 从 retest、restart_core、reset_core_cache、edit_route、check_login、none 选择一项。助手会核实条件、执行适用动作并复测。";

        public static Task<RepairAdvice> AskAsync(RepairAiSettings settings, RepairDiagnostic diagnostic, CancellationToken cancel)
        {
            if (settings != null && settings.UsesVault) return VaultRepairClient.AskAsync(diagnostic,cancel);
            return SendAsync(settings,diagnostic,cancel,30000,null);
        }
#if REPAIR_AI_TESTS
        internal static Task<RepairAdvice> AskFixture(RepairAiSettings settings,RepairDiagnostic d,CancellationToken t,
            int timeoutMs,RemoteCertificateValidationCallback fixturePin)
        { return SendAsync(settings,d,t,timeoutMs,fixturePin); }
#endif
        static async Task<RepairAdvice> SendAsync(RepairAiSettings settings,RepairDiagnostic diag,CancellationToken cancel,
            int timeoutMs,RemoteCertificateValidationCallback fixturePin)
        {
            cancel.ThrowIfCancellationRequested();
            if (settings == null || !settings.IsConfigured)
                throw new RepairAiException("configuration","请先填写并保存 AI 服务地址和模型。");
            Uri target=new Uri(settings.BaseUrl + "/chat/completions");
            int pid; using(var self=Process.GetCurrentProcess()) pid=self.Id;
            using(var relay=settings.HasBackupProxy && !target.IsLoopback
                ? new Relay(Upstream.Parse(settings.BackupProxy), peer=>peer==pid) : null)
            {
                try { return await RequestAsync(settings,diag,cancel,timeoutMs,fixturePin,target,relay).ConfigureAwait(false); }
                catch(RepairAiException)
                {
                    if(relay!=null)
                    {
                        int active,total,failed; string last;
                        relay.Snapshot(out active,out total,out failed,out last);
                        if(failed>0) throw new RepairAiException("backup_proxy",last.Contains("407") || last.Contains("认证") || last.Contains("密码")
                            ? "独立维修代理拒绝认证，请检查该代理的用户名和密码。"
                            : "独立维修代理未能建立隧道，请检查该代理地址、协议和状态。");
                    }
                    throw;
                }
            }
        }
        static async Task<RepairAdvice> RequestAsync(RepairAiSettings settings,RepairDiagnostic diag,CancellationToken cancel,
            int timeoutMs,RemoteCertificateValidationCallback fixturePin,Uri target,Relay relay)
        {
            var req = (HttpWebRequest)WebRequest.Create(target);
            req.Method="POST"; req.Proxy=relay==null ? null : new WebProxy(relay.Endpoint,false);
            req.AllowAutoRedirect=false; req.UseDefaultCredentials=false;
            req.KeepAlive=false; req.ContentType="application/json; charset=utf-8"; req.Accept="application/json";
            req.Timeout=timeoutMs; req.ReadWriteTimeout=timeoutMs; req.MaximumResponseHeadersLength=32;
            if (fixturePin != null) req.ServerCertificateValidationCallback=fixturePin;
            if (settings.HasKey) req.Headers[HttpRequestHeader.Authorization]="Bearer "+settings.Key;
            var json = new JavaScriptSerializer();
            var messages = new[] {
                new {role="system",content=Instruction}, new {role="user",content=json.Serialize((diag ?? new RepairDiagnostic()).SafeFields())}
            };
            byte[] data = Encoding.UTF8.GetBytes(json.Serialize(new {model=settings.Model,messages=messages}));
            req.ContentLength=data.Length;
            var signal = new TaskCompletionSource<bool>();
            using (var timeout = new CancellationTokenSource(timeoutMs))
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel,timeout.Token))
            using (stop.Token.Register(delegate { signal.TrySetResult(true); req.Abort(); }))
            {
                Task<RepairAdvice> work = Task.Run(() => Transfer(req,data,settings.Key));
                await Task.WhenAny(work,signal.Task).ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                {
                    Observe(work);
                    cancel.ThrowIfCancellationRequested();
                    throw new RepairAiException("timeout","AI 服务请求超时，请稍后重试。");
                }
                return await work.ConfigureAwait(false);
            }
        }
        static void Observe(Task task)
        {
            task.ContinueWith(t => { var ignored=t.Exception; },CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
        static RepairAdvice Transfer(HttpWebRequest req,byte[] data,string key)
        {
            try
            {
                using (var body=req.GetRequestStream()) body.Write(data,0,data.Length);
                using (var response=(HttpWebResponse)req.GetResponse())
                {
                    int status=(int)response.StatusCode;
                    if(status<200 || status>=300) throw HttpError(status);
                    if(response.ContentLength>MaxBytes) throw Malformed();
                    using (var source=response.GetResponseStream())
                    using (var bytes=new MemoryStream())
                    {
                        var buffer=new byte[4096]; int read;
                        while ((read=source.Read(buffer,0,buffer.Length))>0)
                        {
                            if(bytes.Length+read>MaxBytes) throw Malformed();
                            bytes.Write(buffer,0,read);
                        }
                        return Decode(bytes.ToArray(),key);
                    }
                }
            }
            catch(WebException e)
            {
                using (var response=e.Response as HttpWebResponse)
                    if(response!=null) throw HttpError((int)response.StatusCode);
                throw TransportError(e.Status);
            }
            catch(IOException) { throw new RepairAiException("transport","AI 服务响应传输中断，请重试。"); }
        }
        internal static RepairAiException TransportError(WebExceptionStatus status)
        {
            switch(status)
            {
                case WebExceptionStatus.NameResolutionFailure: return new RepairAiException("dns","AI 服务域名无法解析，请核对 API Base。");
                case WebExceptionStatus.ConnectFailure: return new RepairAiException("connect","无法连接 AI 服务，请检查地址、端口和线路。");
                case WebExceptionStatus.TrustFailure:
                case WebExceptionStatus.SecureChannelFailure: return new RepairAiException("tls","AI 服务 TLS 握手失败，请核对证书和系统时间。");
                case WebExceptionStatus.Timeout: return new RepairAiException("timeout","AI 服务请求超时，请稍后重试。");
                default: return new RepairAiException("transport","与 AI 服务的连接中断，请重试。");
            }
        }
        static RepairAiException HttpError(int code)
        {
            string tip;
            if(code>=300 && code<400) tip="服务返回重定向，请填写最终 API Base。";
            else switch(code)
            {
                case 401: tip="认证失败，请检查 AI 服务的 API Key。"; break;
                case 403: tip="服务拒绝访问，请检查账号权限及模型授权。"; break;
                case 404: tip="找不到接口或模型，请核对 API Base 和模型标识。"; break;
                case 429: tip="服务限流或配额不足，请稍后重试并检查额度。"; break;
                default: tip=code>=500 ? "服务端暂时出错，请稍后重试。" : "服务拒绝此请求，请核对接口和模型。"; break;
            }
            return new RepairAiException("http_"+code,"AI 服务返回 HTTP "+code+"。"+tip);
        }
        static RepairAiException Malformed()
        {
            return new RepairAiException("invalid_response","AI 服务返回了无效或过大的建议。可重试或更换兼容模型。");
        }
        static XElement Parse(byte[] bytes)
        {
            try
            {
                var limits = new XmlDictionaryReaderQuotas {MaxDepth=24,MaxStringContentLength=MaxBytes,MaxArrayLength=MaxBytes,MaxNameTableCharCount=16384};
                using (var reader=JsonReaderWriterFactory.CreateJsonReader(bytes,limits)) return XDocument.Load(reader).Root;
            }
            catch(XmlException) { throw Malformed(); }
            catch(FormatException) { throw Malformed(); }
        }
        static XElement Field(XElement parent,string name,string type)
        {
            if(parent==null) throw Malformed();
            var fields=parent.Elements(name).Take(2).ToArray();
            if(fields.Length!=1 || (string)fields[0].Attribute("type")!=type) throw Malformed();
            return fields[0];
        }
        static RepairAdvice Decode(byte[] data,string key)
        {
            XElement root=Parse(data);
            var choice=Field(Field(root,"choices","array"),"item","object");
            var message=Field(choice,"message","object");
            if(message.Elements("tool_calls").Any() || message.Elements("function_call").Any()) throw Malformed();
            var finish=choice.Element("finish_reason");
            if(finish!=null && finish.Value!="stop") throw Malformed();
            var role=message.Element("role");
            if(role!=null && role.Value!="assistant") throw Malformed();
            string content=Field(message,"content","string").Value;
            return ReadAdvice(content,key);
        }

        internal static RepairAdvice ReadAdvice(string content,string key)
        {
            if(content.Length>4096) throw Malformed();
            var advice=Parse(Encoding.UTF8.GetBytes(content));
            if((string)advice.Attribute("type")!="object" || advice.Elements().Count()!=2) throw Malformed();
            string summary=Field(advice,"summary","string").Value.Trim(), action=Field(advice,"action","string").Value;
            if (summary.Length<1 || summary.Length>500 || summary.Any(ch => Char.IsControl(ch) || Char.GetUnicodeCategory(ch)==System.Globalization.UnicodeCategory.Format)
                || summary.IndexOfAny(new[]{'`','\u2028','\u2029'})>=0 || summary.Contains("://")
                || !Actions.Split(' ').Contains(action,StringComparer.Ordinal)
                || (key.Length>0 && summary.Contains(key))) throw Malformed();
            return new RepairAdvice {Summary=summary,Action=action};
        }
    }
}
