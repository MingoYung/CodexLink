# CodexLink · 专线助手

Windows x64 桌面应用，集中管理专线连接、应用启动、文件下载与离线网络修复。公开源码基于 **2.1.0.19** 的发布分支。

**仅限非商业使用。** 原创部分采用 [PolyForm Noncommercial 1.0.0](LICENSE)，请保留 [版权声明](NOTICE)。[第三方组件](THIRD_PARTY.md)分别按其原许可提供。项目独立维护，与 OpenAI、Microsoft 和其他集成产品的开发者没有隶属关系。

## 可以做什么

- 按常规、智能或 TUN 模式管理连接，检查出口并查看托管应用的运行状态。
- 在专用 Edge 窗口输入网址或搜索关键词。支持的公开文件会交给独立下载窗口，显示速度、已写入量、进度和预计剩余时间。
- 通过同一个程序的 [Harness 命令行](docs/Harness.md) 提交下载任务，并逐行读取 JSON 进度与 SHA-256 回执。
- 在没有网络时启动内置修复，检查助手遗留的筛选规则和系统代理状态。

## 从源码构建

需要 Windows 10 或 11 x64、.NET Framework 4.8 和 PowerShell 7.2 或更高版本。在仓库根目录运行以下命令。构建过程无需开启专线，也不会启动桌面程序。

~~~powershell
.\Restore-Dependencies.ps1
.\Build.ps1
.\build\CodexLink.exe --download-help | ConvertFrom-Json
~~~

依赖恢复脚本从 NuGet 获取指定版本，核对包与 DLL 的 SHA-256。离线构建可将两个原始包放在同一目录，再运行 `.\Restore-Dependencies.ps1 -Offline -PackageDirectory C:\packages`。具体文件名见 [依赖清单](THIRD_PARTY.md)。

### 运行前准备

助手需要用户自己的线路配置。本版本针对带固定出口信息的美国静态节点设计，启动时会校验已绑定的出口。普通代理地址不一定满足出口验证条件。

网络内核是独立进程。请从 [Clash Verge Rev 2.4.3 的 Windows x64 发行版](https://github.com/clash-verge-rev/clash-verge-rev/releases/tag/v2.4.3) 取得 `verge-mihomo.exe`，核对 [SHA-256](THIRD_PARTY.md) 后放到 `build\runtime\verge-mihomo.exe`。如果自定义了输出位置，`runtime` 目录应与助手程序同级。助手会校验内核并在用户数据目录中缓存已验证的副本。

公开版不附带内核、浏览器、账号、已配置的节点、桌面启动器或维修服务凭据。可选的官网维护、AI 维修、壁纸联动和受管应用需要各自的本机环境。WebView2 相关功能需要 WebView2 Runtime。

### 首次运行与故障恢复

请先在有本机控制台的隔离 Windows 环境中验证。TUN 模式需要管理员权限，会影响整机路由和网络筛选。其他模式可能修改用户系统代理。请勿在唯一的远程连接上首次试用。退出托管会话前请保存应用内的工作，下载未完成时也应等任务结束。

如果需要离线修复，可从「维修」或托盘菜单中进入「离线修复本机网络」。仅在需要复查本机网络状态时执行以下命令，命令会尝试清理可确认归属的旧规则并按需还原代理。

~~~powershell
.\build\CodexLink.exe --repair-network
~~~

## 本地测试

在恢复构建依赖后运行。前两套使用本机回环测试端点，第三套用测试替身替换 WFP 与 DNS 的原生绑定。它们不能证明真实网卡、远程桌面或特定节点在所有环境下可用。

~~~powershell
.\tests\Run-RouteTests.ps1
.\tests\Run-RelayTests.ps1
.\tests\Run-TunStartupRecoveryTests.ps1
~~~

### 下载与 Edge 检查

运行第一条命令可验证已知和未知大小的下载、取消、摘要不符、写入冲突以及 Harness 进度回执。数据来自本地测试流。加上 `-Edge` 时，脚本会额外使用已构建的程序和本机安装的 Edge，在独立临时档案中检查网址识别、新建标签页、镜像链接接管和请求回退。测试代理只在回环地址上响应，不连接实际下载站。

~~~powershell
.\tests\Run-DownloadChecks.ps1
.\tests\Run-DownloadChecks.ps1 -Edge
~~~

渲染图和回执写入 `build\downloads\isolated-*`。它们仅用于本地检查，不应提交到仓库。

## 提交问题

请注明系统版本、使用模式、失败步骤和已脱敏的报错。不要提交节点地址、订阅链接、账号档案、令牌、维修日志原件或包含这些信息的截图。
