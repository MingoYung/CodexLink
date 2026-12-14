using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    internal static class VaultRepairClient
    {
        const string Model = "deepseek-flash";
        const string Operation = "文本对话";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false,true);

        internal static async Task<RepairAdvice> AskAsync(RepairDiagnostic diagnostic,CancellationToken cancellation)
        {
            var json=new JavaScriptSerializer { MaxJsonLength=65536,RecursionLimit=32 };
            var messages=new[] {
                new {role="system",content=RepairAi.Instruction},
                new {role="user",content=json.Serialize((diagnostic??new RepairDiagnostic()).SafeFields())}
            };
            var payload=await InvokeAsync("use_credential",new {name="Deepseek",operation=Operation,
                arguments=new {model=Model,messages=messages,max_tokens=1600}},cancellation).ConfigureAwait(false);
            string content;
            try {content=Value(json.Deserialize<Dictionary<string,object>>(payload),"text") as string;}
            catch(ArgumentException) {throw ProtocolError();}
            catch(InvalidOperationException) {throw ProtocolError();}
            if(String.IsNullOrWhiteSpace(content)) throw ProtocolError();
            return RepairAi.ReadAdvice(content,"");
        }

        internal static async Task<string> InvokeAsync(string tool,object arguments,CancellationToken cancellation,
            ProcessStartInfo isolatedStart=null)
        {
            cancellation.ThrowIfCancellationRequested();
            string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs","LumaVault","LumaVault.exe");
            if (isolatedStart==null && !File.Exists(executable))
                throw new RepairAiException("configuration","找不到本机安装的 Luma Vault。");
            var start = isolatedStart??new ProcessStartInfo(executable,"--mcp") {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,
                RedirectStandardError=true,StandardOutputEncoding=Utf8,WorkingDirectory=Path.GetDirectoryName(executable)
            };
            start.EnvironmentVariables["PYTHONIOENCODING"]="utf-8";
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var client = new Process { StartInfo=start })
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    client.Start();
                    client.BeginErrorReadLine(); // Drain diagnostics without storing service or credential data.
                    using (deadline.Token.Register(delegate { try { client.StandardInput.Close(); if (!client.HasExited) client.Kill(); } catch (Exception) { } }))
                    using (var input = new StreamWriter(client.StandardInput.BaseStream,Utf8,1024,true) { AutoFlush=true,NewLine="\n" })
                    {
                        var json = new JavaScriptSerializer { MaxJsonLength=65536,RecursionLimit=32 };
                        input.WriteLine(json.Serialize(new { jsonrpc="2.0",id=1,method="initialize",@params=new {
                            protocolVersion="2024-11-05",capabilities=new object(),clientInfo=new { name="CodexLink",version="1.6" } } }));
                        var hello = await Reply(client,json,1).ConfigureAwait(false);
                        if (Value(hello,"protocolVersion") as string != "2024-11-05") throw ProtocolError();
                        input.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
                        input.WriteLine(json.Serialize(new { jsonrpc="2.0",id=2,method="tools/call",@params=new {
                            name=tool,arguments=arguments } }));
                        var result = await Reply(client,json,2).ConfigureAwait(false);
                        var parts = Value(result,"content") as System.Collections.IList;
                        if (parts==null || parts.Count!=1) throw ProtocolError();
                        var part = parts[0] as Dictionary<string,object>;
                        string payload = Value(part,"text") as string;
                        if (Value(part,"type") as string!="text" || payload==null) throw ProtocolError();
                        if (Object.Equals(Value(result,"isError"),true)) throw VaultError(payload);
                        return payload;
                    }
                }
                catch (Exception error)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new RepairAiException("timeout","Luma Vault 的调用超时。");
                    if (error is RepairAiException) throw;
                    throw ProtocolError();
                }
                finally
                {
                    try { client.StandardInput.Close(); if (!client.WaitForExit(2500)) client.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (IOException) { }
                }
            }
        }

        static object Value(Dictionary<string,object> source,string name)
        {
            object value;
            return source!=null && source.TryGetValue(name,out value) ? value : null;
        }
        static async Task<Dictionary<string,object>> Reply(Process process,JavaScriptSerializer json,int id)
        {
            string line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            if (line==null || line.Length>65536) throw ProtocolError();
            var msg = json.Deserialize<Dictionary<string,object>>(line);
            if (!Object.Equals(Value(msg,"id"),id) || Value(msg,"jsonrpc") as string!="2.0") throw ProtocolError();
            var result = Value(msg,"result") as Dictionary<string,object>;
            if (result==null) throw ProtocolError();
            return result;
        }
        static RepairAiException VaultError(string text)
        {
            if (text.Contains("未连接") || text.Contains("未运行"))
                return new RepairAiException("vault_locked","请打开桌面的 Luma Vault 并解锁，再点「询问 AI」。");
            if (text.Contains("解锁") || text.Contains("锁定"))
                return new RepairAiException("vault_locked","请在本机解锁 Luma Vault，再点「询问 AI」。");
            if (text.Contains("操作") || text.Contains("凭据") || text.Contains("授权"))
                return new RepairAiException("vault_permission","请在 Luma Vault 的「AI 连接」核对 Deepseek 的「文本对话」授权。");
            if (text.Contains("429") || text.Contains("频率"))
                return new RepairAiException("http_429","DeepSeek 或保险库暂时限流，请稍后重试。");
            return new RepairAiException("transport","保险库未完成 DeepSeek 请求。请检查 AI 连接、账户额度和线路。");
        }
        static RepairAiException ProtocolError()
        {
            return new RepairAiException("invalid_response","未收到有效的保险库回复。请确认 Luma Vault 已启动并开启 AI 连接。");
        }
    }
}
