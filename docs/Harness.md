# Harness 下载接口

自 2.1.0.19 起，专线助手的 GUI 和命令行共用下载策略和进度统计。运行助手并开启服务后，Windows 同一用户、同一登录会话中的 Harness 可直接调用已安装的程序。无需操作 Edge，也无需另装工具。

## 调用

由新版助手启动的 Codex 会收到 `CODEXLINK_EXE`。其他调用方请提供完整安装路径，例如 `C:\Apps\CodexLink\CodexLink.exe`。请把参数分别传给子进程，按 UTF-8 逐行读取标准输出。该程序是 Windows GUI 程序，直接运行可能看不到输出。

```powershell
$exe = $env:CODEXLINK_EXE
if (-not $exe) { $exe = 'C:\Apps\CodexLink\CodexLink.exe' }
& $exe --download-help | ConvertFrom-Json
```

用 Python 接收进度和结果的示例如下。函数只在调用时开始下载。

```python
import json
import os
from pathlib import Path
import subprocess

def download(url, target, digest=None):
    exe = os.environ.get("CODEXLINK_EXE") or r"C:\Apps\CodexLink\CodexLink.exe"
    args = [exe, "--download", url, "--output", str(Path(target).resolve())]
    if digest:
        args.extend(["--sha256", digest])
    result = {}
    with subprocess.Popen(args, stdout=subprocess.PIPE, encoding="utf-8", shell=False) as task:
        for line in task.stdout:
            result = json.loads(line)
            print(result, flush=True)
        code = task.wait()
    if code or result.get("stage") != "complete":
        raise RuntimeError(result.get("message", f"下载助手退出码 {code}"))
    return result
```

- 只提交公开的 HTTPS 文件链接。不要传 Cookie、口令或含临时授权的链接，进程参数可能被系统日志记录。需要登录的内容请在浏览器打开。
- 目标须是已有目录下的本地绝对文件路径。命令不会覆盖同名文件。传入可信的 64 位十六进制 SHA-256 可以校验内容。
- 选择来源时只允许已支持、大小达到 8 MiB 且可核验官方摘要的公开发行文件尝试镜像。其他下载走专线。未启动服务或服务不可用时返回错误，不自动打开专线或修改系统代理。
- 同一助手最多同时接受 4 个命令行任务。服务中断时会撤销访问、取消未完成任务，正常取消或失败时清理临时文件。直接结束下载进程或突然断电可能留下目标目录中的随机 `.codexlink-*.part` 文件。

## 结果

标准输出为每行一条 JSON。较长的任务约每半秒更新一次。请以最后一条 `stage=complete` 和进程退出码 0 为完成依据。

| 字段 | 含义 |
|---|---|
| stage | connecting、preparing、transfer、verifying、saving、complete 或 error。短暂阶段可能略过 |
| route | origin 表示专线原址，mirror 表示经校验的匿名镜像通道。镜像失败回原址时重新计数 |
| bytes、totalBytes | 本次传输已写入字节、总字节。长度未知时总量为空 |
| percent、bytesPerSecond、etaSeconds | 百分比、每秒字节数、估计剩余秒数。无法估计时为空。完成时速度为平均值 |
| output、sha256、verified | 完成时返回保存位置和实际 SHA-256。只有与可信摘要比对成功才返回 verified=true |
| message、code | 状态或错误消息，错误时附退出码 |

退出码 1 表示传输、取消或写入失败，2 表示参数或输出路径错误，3 表示服务不可用或通道已满，4 表示摘要不一致。失败后请检查错误信息再重试。
