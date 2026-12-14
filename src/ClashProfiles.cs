using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexLink
{
    internal sealed class SubscriptionSnapshot
    {
        internal readonly PlanUsage Usage;
        internal readonly List<ImportedNode> Nodes;
        internal SubscriptionSnapshot(PlanUsage usage,List<ImportedNode> nodes) { Usage=usage; Nodes=nodes; }
    }

    internal sealed class ClashProfile
    {
        public readonly string FileName, Path, SelectedNode;
        public readonly PlanUsage CachedUsage;
        private readonly Uri subscription;
        public bool CanRefresh { get { return subscription != null; } }
        internal readonly string UsageKey;
        internal bool IsVip16888 { get { return subscription!=null && subscription.IsDefaultPort &&
            String.Equals(subscription.IdnHost,"my.vip16888.com",StringComparison.OrdinalIgnoreCase); } }

        internal ClashProfile(string file, string path, string selectedNode, PlanUsage usage, Uri subscription)
        {
            FileName = file; Path = path; SelectedNode = selectedNode; CachedUsage = usage;
            this.subscription = subscription;
            if (subscription != null)
                using (var hash = SHA256.Create())
                    UsageKey = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(subscription.AbsoluteUri))).Replace("-","");
        }

        internal async Task<PlanUsage> Refresh(Uri proxy,CancellationToken token)
        {
            return (await FetchAsync(false,token,proxy).ConfigureAwait(false)).Usage;
        }

        internal Task<SubscriptionSnapshot> DownloadNodes(CancellationToken token)
        {
            if(!IsVip16888) throw new InvalidOperationException("该订阅未绑定到已支持的服务商。");
            return FetchAsync(true,token);
        }

        private async Task<SubscriptionSnapshot> FetchAsync(bool readBody,CancellationToken token,Uri proxy=null)
        {
            if (subscription == null) throw new InvalidOperationException("这个本地套餐没有可直接刷新的 HTTPS 订阅地址。");
            var request = (HttpWebRequest)WebRequest.Create(subscription);
            request.Proxy = proxy==null ? null : new WebProxy(proxy,false);
            request.Method = "GET";
            request.AllowAutoRedirect = false;
            request.UserAgent = "clash.meta";
            request.MaximumResponseHeadersLength = 16;
            request.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (deadline.Token.Register(request.Abort))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new IOException("套餐方返回 HTTP " + (int)response.StatusCode + "。");
                        var usage = PlanUsage.FromHeader(response.Headers["Subscription-Userinfo"], DateTimeOffset.Now);
                        if (usage == null) throw new IOException("套餐方没有提供有效的流量数据。");
                        if(!readBody) return new SubscriptionSnapshot(usage,null);
                        using(var stream=response.GetResponseStream())
                        using(var body=new MemoryStream())
                        {
                            const int limit=4*1024*1024;
                            if(response.ContentLength>limit) throw new InvalidDataException("订阅配置超过大小上限。");
                            var buffer=new byte[8192];
                            int read;
                            while((read=await stream.ReadAsync(buffer,0,buffer.Length,deadline.Token).ConfigureAwait(false))>0)
                            {
                                if(body.Length+read>limit) throw new InvalidDataException("订阅配置超过大小上限。");
                                body.Write(buffer,0,read);
                            }
                            token.ThrowIfCancellationRequested();
                            body.Position=0;
                            return new SubscriptionSnapshot(usage,NodeImport.ReadPayload(body));
                        }
                    }
                }
                catch (WebException error)
                {
                    token.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("套餐查询超过 8 秒。");
                    using (var response = error.Response as HttpWebResponse)
                    {
                        if (response != null) throw new IOException("套餐方返回 HTTP " + (int)response.StatusCode + "。");
                    }
                    throw new IOException("无法连接套餐方。可以继续查看上次的套餐数据。");
                }
            }
        }
    }

    internal static class ClashProfiles
    {
        public static string ProfileDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "clash", "profiles"); }
        }

        public static ClashProfile Current(string directory)
        {
            var index = NodeImport.ReadProfileIndex(Path.Combine(directory, "list.yml"));
            int selected;
            var files = Value(index, "files") as List<object>;
            if (files == null || !Int32.TryParse(Value(index, "index") as string, out selected) ||
                selected < 0 || selected >= files.Count)
                throw new InvalidDataException("本机没有可读取的当前 Clash 配置。可手动选择本地 YAML 文件。");
            var profile = FromEntry(directory, files[selected] as Dictionary<string,object>);
            if (profile == null) throw new FileNotFoundException("当前 Clash 配置的本地缓存不存在。可手动选择本地 YAML 文件。");
            return profile;
        }

        public static ClashProfile Find(string directory, string file)
        {
            if (!ValidName(file)) return null;
            var index = NodeImport.ReadProfileIndex(Path.Combine(directory, "list.yml"));
            var files = Value(index, "files") as List<object>;
            if (files == null) return null;
            foreach (object item in files)
            {
                var entry = item as Dictionary<string,object>;
                if (String.Equals(Value(entry, "time") as string, file, StringComparison.Ordinal))
                    return FromEntry(directory, entry);
            }
            return null;
        }

        private static bool ValidName(string name)
        {
            return name != null && Regex.IsMatch(name, @"\A[0-9]{10,16}\.ya?ml\z");
        }

        private static ClashProfile FromEntry(string directory, Dictionary<string,object> entry)
        {
            string file = Value(entry, "time") as string;
            if (!ValidName(file)) return null;
            string path = Path.Combine(directory, file);
            if (!File.Exists(path)) return null;
            var fields = Value(entry, "subInfo") as Dictionary<string,object>;
            PlanUsage usage = PlanUsage.Parse(
                Value(fields, "upload") as string, Value(fields, "download") as string,
                Value(fields, "total") as string, Value(fields, "expire") as string,
                File.GetLastWriteTimeUtc(path));
            Uri url;
            if (!Uri.TryCreate(Value(entry, "url") as string, UriKind.Absolute, out url) || url.Scheme != "https" ||
                url.IsLoopback || url.UserInfo.Length != 0 || url.Fragment.Length != 0) url = null;
            return new ClashProfile(file, path, SelectedLeaf(Value(entry, "selected") as List<object>), usage, url);
        }

        private static string SelectedLeaf(List<object> selections)
        {
            if (selections == null) return null;
            var choices = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (object item in selections)
            {
                var row = item as Dictionary<string,object>;
                string name = Value(row, "name") as string, now = Value(row, "now") as string;
                if (!String.IsNullOrEmpty(name) && !String.IsNullOrEmpty(now)) choices[name] = now;
            }
            string leaf;
            if (!choices.TryGetValue("GLOBAL", out leaf)) return null;
            var visited = new HashSet<string>(StringComparer.Ordinal) { "GLOBAL" };
            string next;
            while (choices.TryGetValue(leaf, out next))
            {
                if (!visited.Add(leaf)) return null;
                leaf = next;
            }
            return leaf;
        }

        internal static object Value(Dictionary<string,object> entry, string name)
        {
            object found;
            return entry != null && entry.TryGetValue(name, out found) ? found : null;
        }
    }

    internal sealed class PlanUsage
    {
        public readonly long Upload, Download, Total;
        public readonly DateTimeOffset Updated;
        public readonly DateTimeOffset? Expires;
        public long Remaining { get { return Math.Max(0, Math.Max(0, Total - Upload) - Download); } }

        private PlanUsage(long upload, long download, long total, DateTimeOffset updated, DateTimeOffset? expires)
        {
            Upload = upload; Download = download; Total = total; Updated = updated; Expires = expires;
        }

        internal static PlanUsage Parse(string upload, string download, string total, string expires, DateTimeOffset updated)
        {
            long up, down, cap, expiry;
            if (!Bytes(upload, out up) || !Bytes(download, out down) || !Bytes(total, out cap) || cap <= 0) return null;
            DateTimeOffset? end = null;
            if (Bytes(expires, out expiry) && expiry > 0 && expiry <= 253402300799L)
                end = DateTimeOffset.FromUnixTimeSeconds(expiry);
            return new PlanUsage(up, down, cap, updated, end);
        }

        public static PlanUsage FromHeader(string header, DateTimeOffset updated)
        {
            if (String.IsNullOrWhiteSpace(header) || header.Length > 4096) return null;
            var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in header.Split(';'))
            {
                int equals = item.IndexOf('=');
                if (equals <= 0) continue;
                string name = item.Substring(0, equals).Trim();
                if (fields.ContainsKey(name)) return null;
                fields.Add(name, item.Substring(equals + 1).Trim());
            }
            string upload, download, total, expire;
            fields.TryGetValue("upload", out upload);
            fields.TryGetValue("download", out download);
            fields.TryGetValue("total", out total);
            fields.TryGetValue("expire", out expire);
            return Parse(upload, download, total, expire, updated);
        }

        private static bool Bytes(string text, out long value)
        {
            return Int64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        public static string Format(long bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };
            double size = bytes;
            int i = 0;
            while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
            return size.ToString(i == 0 ? "0" : "0.##", CultureInfo.CurrentCulture) + " " + units[i];
        }
    }
}
