# 安全政策

## 报告漏洞

请用[私密安全公告](https://github.com/kzhx666/Fingerprint-Browser/security/advisories/new)报告，不要开公开 issue。如果你无法使用公告功能，请通过 GitHub 上的联系方式（见个人主页）联系维护者，邮件主题含 `SECURITY`。

请包含：攻击者能利用该问题做什么、版本或 commit、你的 Windows 版本、复现步骤。在自己机器上做的 PoC 有帮助；针对他人账号的则不需要。

我们争取一周内回复。本项目没有漏洞赏金。

## 这是什么软件

Windows 上的 Chromium 多实例管理器。每个实例有独立的 `--user-data-dir`，指纹由 seed 确定性推导，打过补丁的 Chromium 内核在 C++ 层应用指纹。管理器是 WPF 程序（`app/`），内核补丁在 `kernel/`，配套工具是 `scripts/` 下的 Python 脚本。

指纹改变的是**网站看到的东西**。它不会让本机、本地网络或浏览器数据存储在安全意义上变得更安全。在把凭据交给它之前，请读完下面几节。

## 存了什么、存在哪

除特别说明，全部位于管理器根目录（放 `KZManager.exe` 的那个文件夹）。

| 内容 | 位置 | 保护方式 |
| --- | --- | --- |
| 实例、指纹、代理、账号、标签 | `manager.json`、`profiles/*/profile.json` | 磁盘上的明文 JSON |
| 代理节点凭证（`host:port:user:pass`） | `_proxies/proxy_pool.json` | **磁盘上的明文 JSON** |
| 浏览器配置数据（Cookie、历史、保存的密码、扩展） | `profiles/*/Data/`（Chromium `user-data-dir`） | 仅 Chromium 自身的保护；本程序不加额外加密 |
| 实例绑定的账号备注与 2FA 密钥 | `profile.json`（`accounts`） | 明文 JSON；只有当你设了主密码且该字段经由 `SecurityVault` 写入时才加密 |
| 同步服务密码哈希 + 每用户盐 | `sync-server.db`（SQLite） | PBKDF2-SHA256，20 万轮，随机 16 字节盐 |
| 同步 bearer token | `sync-server.db` | 随机 32 字节 URL-safe token，原样存储 |
| 自动化 API token | `_api-token` | 随机 24 字节十六进制；Windows ACL 仅当前用户可读 |
| Google OAuth 客户端凭据 | `google-oauth.json` | 明文 JSON；启动时注入 Chrome 进程环境变量 |
| 快照 / 备份 | `_snapshots/`、`_backup/` | 明文文件（快照用硬链接去重） |

### 主密码保险箱

`app/SecurityVault.cs` 用 AES-GCM-256，密钥由主密码经 PBKDF2-SHA256（10 万轮）派生。两个限制很重要：

- 盐是**固定字符串**（`KZManager.Vault.Salt.2026`），不是每安装随机生成。因此弱主密码比用随机盐时更容易被预计算表攻击。请使用长且唯一的密码。
- 保险箱锁定时，`Encrypt()` 返回**原样输入**（明文），`Decrypt()` 返回占位符。受保险箱保护的字段只有在它确实解锁并被使用时才受保护。

保险箱是便利性功能，不是用来防御已经拿到你 Windows 账号或配置目录读权限的人。

## 网络端点

没有遥测、没有崩溃上报、没有分析统计。本程序不回连。代码可能访问的全部出站目标：

| 端点 | 何时 | 原因 |
| --- | --- | --- |
| 你配置的代理 / 节点链接（`vless://`、`hysteria2://`、`tuic://`、`shadowsocks://`、SOCKS5） | 实例带代理启动时 | 路由该实例的浏览器流量 |
| 你在各实例里访问的网站 | 你浏览时 | 这就是产品本身 |
| `github.com`（SagerNet/sing-box releases） | 仅当 `node-proxy.py` 需要下载固定版本的 sing-box 内核时 | 节点转本地 SOCKS5 桥接；内核版本固定，经 HTTPS 获取 |
| 你自己的同步服务（默认 `127.0.0.1:8787`；指定 `--host 0.0.0.0` 时另说） | 仅当你使用数据同步工具时 | 书签 / 历史 / 密码 / 扩展同步 |
| `localhost:8790`（LocalApi） | 以 `--api` 启动时 | 给脚本 / Playwright 用的本地自动化 |

### 本地自动化 API

`LocalApi` **只监听 127.0.0.1**（默认端口 8790）。每个请求必须带 `?token=` 或 `X-KZ-Token` 头，否则返回 401。token 在首次启动时随机生成，存入 `_api-token`，并用 Windows ACL 限制为仅当前用户可读。不要通过反向代理或防火墙规则暴露这个端口。

### 同步服务

`scripts/sync-server.py` 是**可选的自托管**服务，使用明文 HTTP（无 TLS）：除非你在前面加了 TLS，否则请把它绑定到 `127.0.0.1`。鉴权方式是 `POST /api/login` 取得的 bearer token；密码用随机盐 + PBKDF2 哈希存储，并用 `hmac.compare_digest` 比较。

**重要**：`passwords` 同步载荷（`logins`）以**明文 JSON** 存储和提供——服务端不会对同步的浏览器密码做静态加密，除非你自己加 TLS，传输也没有加密。任何能读 `sync-server.db`、嗅探连接或偷到 bearer token 的人都能读到保存的浏览器密码。如果这不可接受，就不要同步 `passwords` 这一类，或者把服务只跑在受信任的本机并在前面加 TLS。

## 已知局限（请纳入你的威胁模型）

- 指纹是在一定程度上对**网站**隐藏；它不会对你的 ISP、代理服务商或本地网络隐藏流量。
- 代理凭证和许多实例字段是磁盘上的明文文件。任何有配置目录读权限的人都能读到。
- 同步的浏览器密码不是端到端加密（见上）。
- 保险箱用固定盐，锁定时静默回退到明文。
- 这是一个反检测 / 多账号工具。用它去违反网站条款或规避封禁，责任在你自己。见 README 的免责声明。

## 范围

范围内：让远程方读到主机保存的密码或 token、绕过 LocalApi token、在无 token 或无数据库访问权的情况下读到同步的浏览器密码、篡改补丁内核的构建校验、或让实例连接到非配置指定的代理/端点的缺陷。

范围外：你浏览的网站的安全性、你使用的代理/节点服务商、已在你的 Windows 账号下运行的恶意软件，以及第三方网站对指纹伪装的检测（那是军备竞赛，不是本软件的漏洞）。

---

English version: [SECURITY.md](SECURITY.md).
