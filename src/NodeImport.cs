using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace CodexLink
{
    public sealed class ImportedNode
    {
        public string Name { get; internal set; }
        public string Description { get; internal set; }
        public string Json { get; internal set; }
        public override string ToString() { return Name; }
    }

    public static class NodeImport
    {
        const int MaxFileBytes = 4 * 1024 * 1024;
        const int MaxNodeChars = 65536;
        const string Common = "name type server port udp tfo mptcp ip-version";
        const string Tls = " tls skip-cert-verify fingerprint client-fingerprint name-cert-verify";
        const string V2Transport = " network ws-opts grpc-opts";
        static readonly Dictionary<string,string> Options = new Dictionary<string,string> {
            {"ss","cipher password plugin plugin-opts udp-over-tcp udp-over-tcp-version"},
            {"trojan","password sni alpn" + Tls + V2Transport},
            {"vmess","uuid alterId cipher servername alpn packet-encoding" + Tls + V2Transport},
            {"vless","uuid flow encryption servername alpn packet-encoding reality-opts" + Tls + V2Transport},
            {"hysteria2","password up down ports hop-interval obfs obfs-password sni alpn skip-cert-verify fingerprint"},
            {"http","username password sni headers" + Tls},
            {"socks5","username password" + Tls}
        };
        static readonly HashSet<string> BoolFields = Words("udp tfo mptcp tls skip-cert-verify udp-over-tcp mux v2ray-http-upgrade");
        static readonly HashSet<string> IntFields = Words("port alterId udp-over-tcp-version max-early-data");
        static HashSet<string> Words(string text)
        {
            return new HashSet<string>(text.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries),StringComparer.Ordinal);
        }

        // The low-level event stream never constructs arbitrary tagged types or expands aliases.
        // Bounds apply even when skipping unrelated sections of a full Clash configuration.
        sealed class Reader
        {
            readonly IParser parser;
            int count;
            public Reader(TextReader source) { parser = new Parser(source); Next(); }
            void Next()
            {
                if (++count > 300000) throw new InvalidDataException("配置结构过大，请导出单个节点。");
                parser.MoveNext();
            }
            void Take<T>() where T : ParsingEvent
            {
                if (!(parser.Current is T)) throw new InvalidDataException("配置结构不正确，需使用一个 YAML 文档。");
                Next();
            }
            static bool Tagged(NodeEvent e) { return e != null && !e.Tag.IsEmpty; }
            public List<object> Proxies()
            {
                Take<StreamStart>(); Take<DocumentStart>(); Take<MappingStart>();
                List<object> proxies = null;
                while (!(parser.Current is MappingEnd))
                {
                    Scalar key = parser.Current as Scalar;
                    if (key == null) throw new InvalidDataException("顶层配置名称须为文本。");
                    Next();
                    if (key.Value == "proxies")
                    {
                        if (proxies != null) throw new InvalidDataException("配置含有重复的 proxies 列表。");
                        proxies = Value(0, true) as List<object>;
                        if (proxies == null) throw new InvalidDataException("proxies 必须是显式节点列表。");
                    }
                    else Value(0, false);
                }
                Take<MappingEnd>(); Take<DocumentEnd>(); Take<StreamEnd>();
                if (proxies == null || proxies.Count == 0)
                    throw new InvalidDataException("文件中没有显式 proxies 节点。请从 Clash 导出包含所需节点的本地配置。");
                if (proxies.Count > 4096) throw new InvalidDataException("节点超过 4096 个，请缩小导出范围。");
                return proxies;
            }
            public object Single()
            {
                Take<StreamStart>(); Take<DocumentStart>();
                object root = Value(0,true);
                Take<DocumentEnd>(); Take<StreamEnd>();
                return root;
            }
            object Value(int depth, bool keep)
            {
                if (depth > 40) throw new InvalidDataException("配置嵌套过深，请导出单个节点。");
                ParsingEvent ev = parser.Current;
                bool tagged = Tagged(ev as NodeEvent);
                Scalar scalar = ev as Scalar;
                if (scalar != null)
                {
                    Next();
                    return keep && !tagged ? scalar.Value : null;
                }
                if (ev is AnchorAlias) { Next(); return null; }
                if (ev is SequenceStart)
                {
                    Next();
                    var items = keep ? new List<object>() : null;
                    while (!(parser.Current is SequenceEnd))
                    {
                        object item = Value(depth+1,keep);
                        if (keep) items.Add(item);
                    }
                    Next(); return tagged ? null : items;
                }
                if (!(ev is MappingStart)) throw new InvalidDataException("节点包含无效的 YAML 结构。");
                Next();
                var map = keep ? new Dictionary<string,object>(StringComparer.Ordinal) : null;
                while (!(parser.Current is MappingEnd))
                {
                    string key = Value(depth+1, keep) as string;
                    object val = Value(depth+1, keep);
                    if (!keep) continue;
                    if (key == null) key = "#complex-key";
                    if (map.ContainsKey(key)) val = null;
                    map[key] = val;
                }
                Next(); return tagged ? null : map;
            }
        }

        public static List<ImportedNode> Read(string file)
        {
            using (var stream = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if (stream.Length > MaxFileBytes) throw new InvalidDataException("配置超过 4 MiB，请只导出需要的节点。");
                return ReadPayload(stream);
            }
        }

        internal static List<ImportedNode> ReadPayload(Stream stream)
        {
            List<object> entries;
            using (var source = new StreamReader(stream,new UTF8Encoding(false,true),true,4096,true))
            {
                try { entries = new Reader(source).Proxies(); }
                catch (YamlException e) { throw new InvalidDataException("YAML 格式有误，请检查第 " + e.Start.Line + " 行附近。"); }
                catch (DecoderFallbackException) { throw new InvalidDataException("无法识别配置编码，请以 UTF-8 保存后重试。"); }
            }
            var result = new List<ImportedNode>();
            foreach (object entry in entries)
            {
                var map = entry as Dictionary<string,object>;
                string label = DisplayName(map, result.Count + 1);
                try { result.Add(ConvertNode(map, label)); }
                catch (InvalidDataException e) { result.Add(new ImportedNode { Name=label, Description=e.Message }); }
            }
            return result;
        }

        internal static Dictionary<string,object> ReadProfileIndex(string file)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > 1024 * 1024) throw new InvalidDataException("Clash 的本地配置索引过大。");
                using (var source = new StreamReader(stream, new UTF8Encoding(false, true), true))
                {
                    try
                    {
                        var map = new Reader(source).Single() as Dictionary<string,object>;
                        if (map == null) throw new InvalidDataException("Clash 的本地配置索引格式不正确。");
                        return map;
                    }
                    catch (YamlException) { throw new InvalidDataException("Clash 的本地配置索引暂时无法读取。"); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Clash 的本地配置索引需要有效的 UTF-8 编码。"); }
                }
            }
        }
        public static ImportedNode Validate(string json)
        {
            if (String.IsNullOrEmpty(json) || json.Length > MaxNodeChars || json[0] != '{')
                throw new InvalidDataException("已保存节点的数据不完整，请重新导入。");
            try
            {
                var map = new Reader(new StringReader(json)).Single() as Dictionary<string,object>;
                return ConvertNode(map, "CodexEgress");
            }
            catch (YamlException) { throw new InvalidDataException("已保存的节点格式有误，请重新导入。"); }
        }
        static string DisplayName(Dictionary<string,object> map, int index)
        {
            object v;
            string name = map != null && map.TryGetValue("name",out v) ? v as string : null;
            return String.IsNullOrWhiteSpace(name) || name.Length > 160 || name.Any(Char.IsControl)
                ? "节点 " + index : name;
        }
        static string FieldName(string field)
        {
            return Regex.IsMatch(field, "^[a-zA-Z0-9._-]{1,64}$") ? field : "（未知字段）";
        }
        static string Required(Dictionary<string,object> node, string field)
        {
            object value;
            string str = node.TryGetValue(field,out value) ? value as string : null;
            if (String.IsNullOrWhiteSpace(str)) throw new InvalidDataException("缺少有效的 " + field + " 字段。");
            return str;
        }
        static ImportedNode ConvertNode(Dictionary<string,object> raw, string label)
        {
            if (raw == null) throw new InvalidDataException("节点须直接填写，无法导入引用或标签。");
            Required(raw,"name");
            string type = Required(raw,"type"), server = Required(raw,"server");
            string options;
            if (!Options.TryGetValue(type,out options)) throw new InvalidDataException("不支持节点协议 " + FieldName(type) + "。");
            IPAddress addr;
            if (!IPAddress.TryParse(server, out addr) && Uri.CheckHostName(server) != UriHostNameType.Dns)
                throw new InvalidDataException("server 须为服务器域名或 IP 地址。");
            Required(raw,"port");
            if (type == "ss" || type == "trojan" || type == "hysteria2") Required(raw,"password");
            if (type == "ss" || type == "vmess") Required(raw,"cipher");
            if (type == "vmess" || type == "vless") Required(raw,"uuid");
            string plugin = raw.ContainsKey("plugin") ? Required(raw,"plugin") : "";
            if (plugin != "" && plugin != "obfs" && plugin != "v2ray-plugin")
                throw new InvalidDataException("仅支持 Shadowsocks 内置 obfs 和 v2ray-plugin 插件。");
            if (raw.ContainsKey("plugin-opts") && plugin == "") throw new InvalidDataException("plugin-opts 缺少插件名称。");
            if (raw.ContainsKey("network") && !Words("tcp ws grpc").Contains(Required(raw,"network")))
                throw new InvalidDataException("network 当前支持 tcp、ws 或 grpc。");
            var node = Normalize(raw,Words(Common + " " + options),"",plugin);
            node["name"] = "CodexEgress";
            string canonical = new JavaScriptSerializer().Serialize(node);
            if (canonical.Length > MaxNodeChars) throw new InvalidDataException("单个节点超过 64 Ki 字符。");
            return new ImportedNode { Name=label, Description=type.ToUpperInvariant() + " · " + server + ":" + node["port"], Json=canonical };
        }
        static Dictionary<string,object> Normalize(Dictionary<string,object> source, HashSet<string> allowed,
            string prefix, string plugin)
        {
            var result = new Dictionary<string,object>(StringComparer.Ordinal);
            foreach (var pair in source.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                string key = pair.Key, path = prefix + FieldName(key);
                if (!allowed.Contains(key)) throw new InvalidDataException("当前不支持节点字段 " + path + "。");
                if (pair.Value == null) throw new InvalidDataException(path + " 含有重复键、标签或别名，请展开后导入。");
                string nested = null;
                switch (key)
                {
                    case "ws-opts": nested = "path headers max-early-data early-data-header-name v2ray-http-upgrade"; break;
                    case "grpc-opts": nested = "grpc-service-name"; break;
                    case "reality-opts": nested = "public-key short-id"; break;
                    case "plugin-opts": nested = plugin == "obfs" ? "mode host" : "mode host path tls mux skip-cert-verify fingerprint name-cert-verify headers v2ray-http-upgrade"; break;
                }
                if (nested != null)
                {
                    var inner = pair.Value as Dictionary<string,object>;
                    if (inner == null) throw new InvalidDataException(path + " 须为键值表。");
                    result[key] = Normalize(inner,Words(nested),path + ".",plugin);
                }
                else if (key == "headers")
                {
                    var inner = pair.Value as Dictionary<string,object>;
                    if (inner == null || inner.Count > 32) throw new InvalidDataException(path + " 须为最多 32 项的 HTTP 标头表。");
                    var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var h in inner)
                    {
                        if (!Regex.IsMatch(h.Key,"^[A-Za-z0-9-]{1,80}$") || headers.ContainsKey(h.Key))
                            throw new InvalidDataException(path + " 含有无效或重复的 HTTP 标头名。");
                        headers[h.Key] = Text(h.Value,path);
                    }
                    result[key] = headers;
                }
                else if (key == "alpn")
                {
                    var values = pair.Value as List<object>;
                    if (values == null || values.Count > 16) throw new InvalidDataException("alpn 须为短文本列表。");
                    result[key] = values.Select(v => Text(v,path)).ToArray();
                }
                else
                {
                    string s = Text(pair.Value,path);
                    if (BoolFields.Contains(key))
                    {
                        bool b;
                        if (!Boolean.TryParse(s,out b)) throw new InvalidDataException(path + " 须为 true 或 false。");
                        result[key] = b;
                    }
                    else if (IntFields.Contains(key))
                    {
                        int n;
                        if (!Int32.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out n)
                            || (key=="port" && (n<1 || n>65535)))
                            throw new InvalidDataException(path + " 的整数值或范围无效。");
                        result[key] = n;
                    }
                    else result[key] = s;
                }
            }
            return result;
        }
        static string Text(object value, string path)
        {
            string s = value as string;
            if (s == null || s.Length > 8192 || s.Any(Char.IsControl))
                throw new InvalidDataException(path + " 须为不含控制字符的单行文本。");
            return s;
        }
    }
}
