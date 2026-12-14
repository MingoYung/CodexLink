# 第三方组件

公开仓库仅保留源码、项目资源和许可说明。下列组件各自的许可不受 CodexLink 非商业条款影响。

| 组件 | 获取方式 | 许可与范围 |
| --- | --- | --- |
| [YamlDotNet 16.3.0](https://www.nuget.org/packages/YamlDotNet/16.3.0) | `yamldotnet.16.3.0.nupkg` 的 net47 DLL | [MIT](vendor/YamlDotNet-LICENSE) |
| [Microsoft.Web.WebView2 1.0.4370.26](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4370.26) | `microsoft.web.webview2.1.0.4370.26.nupkg` 的 .NET Framework 组件与 x64 Loader | [微软随包许可](vendor/webview2/LICENSE.txt) |
| Antigravity 界面语言适配 | 项目内的语言资源与相关适配保留原作者 TeacherXuAI 的许可 | [MIT](vendor/AntigravityLanguage.LICENSE) |
| [Mihomo v1.19.15](https://github.com/MetaCubeX/mihomo/tree/c5fe3670eff8ac030702959099505522aa7c0caa) | 用户单独提供的外部程序，通过独立进程运行 | [GPL-3.0](vendor/mihomo-v1.19.15-LICENSE) |

## 校验 Windows x64 内核

本项目适配 [Clash Verge Rev 2.4.3](https://github.com/clash-verge-rev/clash-verge-rev/releases/tag/v2.4.3) 的 `Clash.Verge_2.4.3_x64-setup.exe` 所含的 `verge-mihomo.exe`。这里只给出用于比对的摘要。

| 文件 | SHA-256 |
| --- | --- |
| Clash.Verge_2.4.3_x64-setup.exe | `b69432b6e3f7af9c67bd31f8146b54421f913290cf0e8ae0ebc213e9acfc69bf` |
| verge-mihomo.exe | `5107a529626241e4cc68feb33b0250d5cc1531cdc4ab1b0392b3b5b163769202` |

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\build\runtime\verge-mihomo.exe
```

内核版本和摘要须匹配。发生不一致时，请检查发行版本、架构和文件来源。不要禁用完整性校验。
