# PortBridge 拓展接口 v1

拓展由独立的 Windows x64 程序和本地 WebView2 界面组成。宿主负责下载、安装、窗口、主题、文件选择与消息转发。每个拓展同时打开一个窗口，重复打开会激活已有窗口。窗口关闭时，宿主关闭程序的标准输入，等待最多 4 秒后结束仍在运行的进程。

## 包与目录

ZIP 根目录包含 `extension.json`、`ui/index.html`、`worker/` 下的程序及其运行依赖和授权文件。拓展的版本独立于主程序。参考 [DB管理清单](../extensions/db/extension.json)、[前端桥接](../extensions/db/ui/bridge.ts) 和 [工作进程](../extensions/db/worker/Program.cs)。

| 清单字段 | v1 约定 |
| --- | --- |
| `schemaVersion` | 数字 1 |
| `id` | 以小写字母开头，仅用小写字母、数字和连字符，最长 48 个字符，避开 Windows 保留名 |
| `name`、`description` | 单行显示名称和简介，分别不超过 60、400 个字符 |
| `version`、`minHostVersion` | 拓展版本及最低主程序版本，均用三个十进制数字段，例如 `1.0.0` |
| `entry` | `worker/` 下的相对入口，如 `worker/PortBridge.Database.exe` |

每个源码目录 `extensions/<id>/` 包含清单、可通过 `dotnet publish` 构建的 `worker/` 和复用主程序依赖的 `ui/` 项目。运行 `./build.ps1` 后，将 `dist/PortBridge-extensions.json` 和其中列出的 `PortBridge-<id>-<version>-win-x64.zip` 与安装包放入同一稳定版 Release。构建脚本生成目录对象。

```json
{
  "schemaVersion": 1,
  "extensions": [
    {
      "manifest": {
        "schemaVersion": 1,
        "id": "db",
        "name": "DB管理",
        "description": "浏览数据库并执行 SQL。",
        "version": "1.0.0",
        "minHostVersion": "1.2.0",
        "entry": "worker/PortBridge.Database.exe"
      },
      "asset": "PortBridge-db-1.0.0-win-x64.zip",
      "size": 12345,
      "sha256": "<64 位小写十六进制摘要>"
    }
  ]
}
```

示例中的大小和摘要仅展示格式。宿主只读取 `Nortea575/PortBridge` 最新稳定版的已上传附件。目录和 ZIP 均须匹配 GitHub 提供的大小及 SHA-256，ZIP 内清单还要与目录一致。目录最大 1 MiB，单包最大 256 MiB，解压后最多 512 MiB、4096 个条目。包内禁止绝对路径、父目录引用、重复文件名和符号链接。可在 **应用设置 → 拓展市场 → 从本地安装** 验证开发包。

## 消息

界面通过 `window.chrome.webview.postMessage` 发送对象，用 `window.chrome.webview.addEventListener('message', handler)` 接收 `event.data`。除 `host.` 命令外，宿主把请求转发到进程的标准输入，并把标准输出转发回界面。每行一条无 BOM 的 UTF-8 JSON 消息，禁止在标准输出打印调试文本。

```json
{"id":"1","action":"db.tables","data":{}}
{"id":"1","ok":true,"result":{"tables":[]}}
{"id":"2","ok":false,"error":"请先连接数据库。"}
```

`id` 是由界面分配的非空请求标识符。每个请求返回一条具有相同 `id` 的响应。拓展自有操作使用自己的前缀。DB管理对普通操作串行发送请求，允许 `db.cancel` 与正在执行的操作并发。

| 宿主命令 | 输入和返回 |
| --- | --- |
| `host.context` | 空对象，返回 `{dark,forwards:[{name,host,port}]}`。仅列出已启动的本地 TCP 转发。 |
| `host.dirty` | `{dirty:true}` 开启退出确认，完成保存或事务后发送 `{dirty:false}`，返回 `null`。 |
| `host.openFile`、`host.saveFile` | 空对象，返回用户选择的本机路径，取消时返回空字符串。文件由拓展自己读写。 |

主题切换时，宿主主动发送 `{"type":"theme","dark":true}` 或对应浅色消息。请在挂载时先请求 `host.context`。宿主只受理当前拓展界面发出的消息，不开放主程序的 SSH 凭据或服务器管理命令。拓展进程以当前 Windows 用户权限运行，能够访问该账户可读写的文件。卸载和升级会替换拓展目录，请将用户文档保存在目录外。
