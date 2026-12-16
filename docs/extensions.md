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
| `host.servers` | 需要宿主 1.3.0。`data` 可为空对象或任意值，返回 `{servers:[{id,name,kind,host,port,user,auth,defaultPage,sshState,sshSessionId}]}`。详见下文。 |
| `host.ssh.connect` | 需要宿主 1.3.0。`{serverId}`，返回 `{serverId,sessionId}`。详见下文。 |
| `host.ssh.exec` | 需要宿主 1.3.0。`{sessionId,command,timeoutMs?}`，返回 `{exitStatus,stdout,stderr}`。详见下文。 |
| `host.credentials` | 需要宿主 1.3.0。`{serverId}`，返回该服务器活动 SSH 会话的凭据。详见下文。 |

主题切换时，宿主主动发送 `{"type":"theme","dark":true}` 或对应浅色消息。请在挂载时先请求 `host.context`。宿主只受理当前拓展界面发出的消息。拓展进程以当前 Windows 用户权限运行，能够访问该账户可读写的文件。卸载和升级会替换拓展目录，请将用户文档保存在目录外。

## 服务器、SSH 会话与凭据

以下宿主命令需要 PortBridge 1.3.0 或更高版本，拓展应在清单中把 `minHostVersion` 设为 `1.3.0`。`data` 均为 JSON 对象。成功时 `result` 为下述返回值；失败时为 `{id, ok:false, error:"..."}`，`error` 是可直接展示的错误消息。除非另有说明，`id` 和 `data` 的规则与上文相同。

### 服务器列表 `host.servers`

`data` 可为空对象或任意值。返回当前配置中的服务器，顺序与 PortBridge 中的服务器配置一致：

```json
{"id":"s1","action":"host.servers","data":{}}
{"id":"s1","ok":true,"result":{"servers":[{"id":"a1","name":"工作站","kind":"ssh","host":"example.com","port":22,"user":"operator","auth":"key","defaultPage":"auto","sshState":"online","sshSessionId":"3f0c..."}]}}
```

- `sshState` 是该服务器当前的 SSH 状态：`offline`、`connecting`、`online`、`failed` 或 `disconnecting`。FTP、FTPS 等非 SSH 服务器也会列出，其 `sshState` 为 `offline`、`sshSessionId` 为空字符串。
- `sshSessionId` 仅在存在已连接的在线 SSH 会话时是该会话的标识，否则为空字符串 `""`。
- 返回值不包含密码、私钥口令或私钥路径。`auth` 只是配置的认证方式（`password` 或 `key`）。

### 连接 SSH 会话 `host.ssh.connect`

`data` 为 `{"serverId":"<服务器 id>"}`，返回 `{"serverId":"<服务器 id>","sessionId":"<会话 id>"}`。

```json
{"id":"s2","action":"host.ssh.connect","data":{"serverId":"a1"}}
{"id":"s2","ok":true,"result":{"serverId":"a1","sessionId":"3f0c..."}}
```

- 服务器已有在线的 SSH 会话时直接返回该会话的 `sessionId`，不会重复连接。
- 否则由宿主发起连接：密码或私钥口令输入提示、主机指纹确认或拒绝均由 PortBridge 主窗口完成，拓展不会收到用户输入。连接成功后主界面会收到通常的连接状态更新。
- `serverId` 不存在时返回「未找到对应的服务器。」；服务器不是 `ssh` 类型时返回「该服务器不支持 SSH 会话。」；该服务器正在连接或断开时请求会失败；用户在认证提示中取消时返回「已取消。」；宿主正在退出时返回取消错误。
- 该命令会等待用户完成提示；等待期间宿主仍可处理其他请求。

### 执行远程命令 `host.ssh.exec`

`data` 为 `{"sessionId":"<会话 id>","command":"<远程命令>","timeoutMs":15000}`，`timeoutMs` 可省略。返回：

```json
{"id":"s3","action":"host.ssh.exec","data":{"sessionId":"3f0c...","command":"uname -s","timeoutMs":5000}}
{"id":"s3","ok":true,"result":{"exitStatus":0,"stdout":"Linux\n","stderr":""}}
```

- 宿主在匹配的现有 SSH 会话上执行命令，不新建连接。`sessionId` 必须对应一个当前在线且已连接的 SSH 会话；否则返回「SSH 会话已结束或不存在。」。
- `command` 不能为空或仅空白，否则返回「命令不能为空。」。
- `timeoutMs` 缺省为 `15000`，必须是 `1`–`120000` 的整数；零、负数、小数、字符串或越界值返回「timeoutMs 范围为 1–120000。」。
- `exitStatus` 是远程命令的退出码；服务器没有返回退出码（例如进程被信号终止）时为 `-1`。`stdout`、`stderr` 按 UTF-8 解码后原样返回，不合并、不裁剪。
- 超时后宿主向远端发送终止信号并返回错误「SSH 命令执行超时（15000 ms）。」（括号内为本次 `timeoutMs`）；宿主退出时命令被取消并返回取消错误。
- 命令通过 SSH 的 exec 通道执行，不分配伪终端；需要终端交互的程序不适用。输出保存在内存中，大输出会占用较多内存。

### 读取活动会话凭据 `host.credentials`

`data` 为 `{"serverId":"<服务器 id>"}`。仅当该服务器当前存在活动的在线 SSH 会话时可用，否则返回「该服务器没有活动的 SSH 会话，无法提供凭据。请先连接。」；`serverId` 不存在时返回「未找到对应的服务器。」。

```json
{"id":"s4","action":"host.credentials","data":{"serverId":"a1"}}
{"id":"s4","ok":true,"result":{"auth":"password","password":"<密码>","hostKeyFingerprint":"SHA256:..."}}
{"id":"s4","ok":true,"result":{"auth":"key","keyPath":"C:\\Users\\operator\\.ssh\\id_ed25519","passphrase":"<私钥口令，可为空字符串>","hostKeyFingerprint":""}}
```

- 密码认证返回 `auth:"password"` 与 `password`；密钥认证返回 `auth:"key"`、完整私钥路径 `keyPath` 和本次连接使用的口令 `passphrase`（未加密的私钥为空字符串）。两种认证都带 `hostKeyFingerprint`。
- `hostKeyFingerprint` 是宿主已信任的该服务器 `"{host}:{port}"` 指纹（形如 `SHA256:...`）；没有信任记录时为空字符串。
- 返回的认证方式、口令和私钥路径是建立当前会话时实际使用的值，不随之后对服务器配置的编辑而改变。
- 会话断开、连接失败、宿主断开该服务器或退出后，凭据立即清除，再次调用会失败；重新连接后返回新会话实际使用的凭据。

### 安全模型

从 PortBridge 1.3.0 起，任意已安装的拓展都可以调用上述命令，获得用户当前在线 SSH 会话的远程命令执行能力与明文凭据（密码或私钥口令），并以当前 Windows 用户权限运行。凭据只在当前宿主进程内、对应的活动 SSH 会话存在期间可用，断开或失败后清除；宿主不会把它们写入磁盘，也不会放入日志、状态消息或导出文件。扩展清单没有权限声明，安装拓展即视为信任该拓展，请只安装来源可信的拓展。`host.context` 等原有宿主命令的行为保持不变。
