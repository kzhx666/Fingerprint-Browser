# KZ 指纹浏览器

**简体中文** | [English](README.en.md)

Windows 平台上的 **Chromium 多开 + 指纹隔离** 方案，由两部分组成：

| 组成 | 作用 |
|---|---|
| **WPF 管理器**（`app/`） | 管理几十个互相隔离的浏览器实例：指纹、代理、时区、语言、克隆、快照、数据同步 |
| **定制 Chromium 内核**（`kernel/`） | 在 C++ 层直接改写浏览器报告的硬件与渲染参数，而不是在 JS 层做 hook |

> **两者必须配套使用。**
> 只部署管理器、不部署打过补丁的内核，指纹功能不会生效——管理器发出的参数会被原版内核忽略。
> 内核需要自行编译，或使用发布包中已编译好的 `App/` 目录。

完整上手流程见 [`docs/使用指南.md`](docs/使用指南.md)，设计与实现细节见 [`docs/项目说明.md`](docs/项目说明.md)，93 项内核补丁逐条说明见 [`docs/内核补丁清单.md`](docs/内核补丁清单.md)。

---

## 目录

- [工作原理](#工作原理)
- [功能概览](#功能概览)
- [快速开始](#快速开始)
- [内核补丁](#内核补丁)
- [编译](#编译)
- [目录结构](#目录结构)
- [配置说明](#配置说明)
- [默认浏览器路由](#默认浏览器路由)
- [命令行工具](#命令行工具)
- [内核补丁清单](docs/内核补丁清单.md)
- [常见问题](#常见问题)

---

## 工作原理

多开浏览器不难，难的是**让每个实例看起来像一台不同的机器**，而且这台"机器"的所有参数彼此自洽。

本项目的做法分三层：

**1. 实例隔离**
每个实例一个独立 `--user-data-dir`，Cookie、缓存、扩展、书签完全独立，进程之间不共享任何状态。

**2. 指纹由种子推导**
每个实例只有一个 `seed` 整数。CPU 核数、内存、屏幕分辨率、像素比、Canvas 噪声、WebGL 显卡型号、Audio 噪声、字体列表、时区、语言、地理位置全部由这一个数字确定性地推导出来。

```
同 seed → 同一台机器
换 seed → 换一台新机器
```

因此克隆一个实例并换 seed，得到的是一台"同型号但不同个体"的机器；而同一 seed 在任何时候打开，指纹都完全一致——这对需要长期保持同一身份的账号是必要条件。

**3. 内核层生效**
上述参数由内核在 C++ 层直接改写返回值：

| 参数 | 改写位置 |
|---|---|
| `navigator.platform` / UA / UA-CH | 三处必须一致，否则会被交叉比对识破 |
| `Intl.DateTimeFormat().resolvedOptions().timeZone` | ICU 层 |
| `navigator.language` + `Accept-Language` 请求头 | 渲染层 + 网络层同时改 |
| CPU 核数 / 内存 / 屏幕 / 像素比 | 硬件查询接口 |
| Canvas / WebGL / Audio | 读取时注入每实例独立噪声 |
| 字体列表 | 按伪装平台过滤（macOS 110 / Windows 136 / Linux 87 种） |
| Geolocation | 直接接管，返回设定经纬度 |
| WebRTC | 四档：直连 / 替换为代理 IP / 指定 IP / 完全禁用 |

---

## 功能概览

### 实例管理

- **多实例隔离** —— 独立 `user-data-dir`，互不影响
- **拖动排序** —— 行首把手拖动，实时显示插入位置
- **克隆** —— 仅复制配置（自动换新 seed），或连数据一起复制
- **快照** —— 硬链接去重，6441 个文件只占 6.3 MB
- **数据同步** —— 书签 / 历史 / 密码 / 扩展从 A 同步到 B，自动备份
- **批量操作** —— 多选启动、批量打包、批量清理缓存
- **实时搜索** —— 按名称、标签、平台、时区、seed 过滤

### 指纹与一致性

- **一键生成指纹** —— 自动组合出彼此相容的软硬件方案（CPU / GPU / 内存 / 分辨率 / DPR）
- **一致性矩阵** —— 锁定 `UA ↔ UA-CH ↔ 平台 ↔ 渲染管线 ↔ 屏幕 ↔ 字体 ↔ 硬件`，避免"Mac 报 Intel 核显"这类矛盾
- **真机画像库** —— 内置 Windows 11/10、macOS（Apple Silicon / Intel）、Linux 桌面采集样本
- **冲突诊断与一键修复** —— 检测 OS↔GPU 冲突、W3C 8GB 内存上限、触控/DNT 异常、WebRTC 泄漏、语言与出口国家不符，支持弹窗内「一键修复冲突」
- **可视化回归** —— 内置真实浏览器探针，覆盖 Windows 3-Seed + macOS (Apple Silicon `arm`) + Linux (Mesa) + DedicatedWorker 33 项全量回归

### 网络与代理

- **代理管理** —— 池化管理、分组、批量导入（`host:port:user:pass`）、并发测速、自动分配
- **地域联动** —— 配置代理后一键提取出口 IP，自动匹配时区、经纬度、推荐语言
- **断线熔断** —— 代理异常时内核级阻断全部流量（DNS / WebRTC / IPv6 / QUIC），禁止回退直连
- **节点库** —— 订阅链接批量导入 vless / vmess / trojan / hysteria2 / tuic / shadowsocks，支持按实例开关国内直连分流 (`cnBypass`)
- **节点池** —— 多节点自动故障转移，基于真实 SOCKS5 CONNECT 探测
- **欺诈度预检** —— 区分机房 IP / 住宅 IP，高风险代理标红

### 账号与数据

- **账号资料与 2FA 验证码** —— 实例可绑定多个平台账号，内置 RFC 6238 TOTP 动态验证码（支持 Base32 与 `otpauth://totp/...` URI，实时倒计时与一键复制）
- **Cookie 管理中心** —— 多行可视化窗口，支持 JSON / Netscape 文件导入、通过 CDP 实时导出运行中浏览器全部 Cookie、去重与一键注入（同步提供本地 API `/cookies/inject` 与 `/cookies/export`）
- **本地保险箱** —— 独立随机盐 PBKDF2-SHA256 + AES-256-GCM 遮罩主密码加密账号密码与 2FA 密钥
- **多窗口动作同步** —— 基于 Win32 全局低级钩子 + CDP 导航同步，支持相对坐标鼠标/键盘/滚轮广播与实时排除从窗口
- **扩展管理** —— 本地 `_extensions` 目录批量预装
- **彩色标签** —— 自定义标签（养号期 / 已实名 / 主账号…），支持交集并集筛选
- **健康总览** —— 代理状态、指纹健康分、Cookie 有效期、磁盘占用一览
- **细粒度清理** —— 只清缓存 / IndexedDB / ServiceWorker，保留 Cookie、书签、密码

### 浏览器界面增强

- **右侧垂直侧边栏** —— 书签、阅读清单、历史、下载、自定义站点图标，以及底部**实例状态 / 一键指纹自检**按钮
- **自定义站点** —— 点 `+` 自动抓取当前网页的标题与图标加入侧边栏；右键可打开 / 编辑 / 移除
- **8 向鼠标手势** —— 右键拖拽支持后退(`L`) / 前进(`R`) / 关闭(`DR`) / 刷新(`DU`) / 新标签(`U`) / 上下标签(`UL`/`UR`) / 恢复标签(`DL`)
- **默认浏览器路由** —— 外部链接落到"你正在用的那个实例"，在它已有窗口里开新标签，不新开浏览器
- **深浅色主题** —— 即时切换

---

## 快速开始

### 1. 准备

- Windows 10 / 11 x64
- 发布包：`KZBrowser-Portable-*.zip`（含内核 + 管理器 + 工具）
- 自行编译需要：Visual Studio 2022、depot_tools、.NET 10 SDK、Python 3.11+

### 2. 部署

解压发布包到任意目录（路径不要含空格）：

```
KZBrowser/
├── App/               定制 Chromium 内核
├── KZManager.exe      管理器
├── node-proxy.py      节点工具
└── ...
```

### 3. 启动

双击 `KZManager.exe`（或 `启动管理器.bat`）。

首次启动会在同目录生成 `manager.json` 与 `_proxies`、`_snapshots`、`_backup` 等目录。

### 4. 建实例

1. 点「新建」，填写名称、平台、时区、语言
2. 点「生成」自动产出相容的指纹方案
3. 需要代理时在「代理」页填入节点
4. 双击实例启动

### 5. 验证指纹

实例启动后，从管理器点「指纹自检」，会在浏览器内打开自检页并逐项判定：

```
navigator.platform      macOS ✅
UA / UA-CH 一致性        ✅
时区                    America/New_York ✅
Canvas 噪声              已注入 ✅
WebGL 渲染器            Apple M2 ✅
WebRTC 私网泄漏          无 ✅
```

全部为绿色即表示伪装生效。

---

## 内核补丁

### 一键打补丁

```bash
# 应用全部补丁（幂等，重复执行安全）
python kernel/apply_patches.py C:\chromium\src

# 只检查，不写入
python kernel/apply_patches.py C:\chromium\src --check

# 补丁自测（首次应用 + 幂等 + 锚点校验）
python kernel/test_patches.py
```

当前共 **95 项补丁**（适配 Chromium `160.0.8195.18` + Chrome++ `1.20.2`），覆盖多 OS 指纹（含 Worker 一致性、Apple Silicon UA-CH `architecture=arm` 与多 OS WebGL/WebGPU 联动）、原生 SOCKS5 账密、侧边栏、8 向鼠标手势、便携密钥等模块。

### 补丁设计

- **锚点式**：每个补丁按源码中的唯一代码片段定位，不依赖行号
- **幂等**：已打过的补丁报告 `ALREADY`，不会重复插入
- **可校验**：`--check` 在生产源码树上零写入，只做一致性比对
- **资源化**：侧边栏等大段实现存放在 `kernel/sidebar/*.txt`，按锚点原样注入，避免补丁脚本与真实源码脱节

### 验收门禁

发布前必须全部通过（定义见 `kernel/CHROMIUM_VERSION`）：

```bash
python kernel/test_patches.py                      # 补丁全绿
python tests/test_data_integrity.py                # 数据工具全绿
python kernel/apply_patches.py C:\chromium\src --check   # 生产树零漂移
python kernel/run_browser_regression.py            # 真实浏览器回归
```

---

## 编译

### 管理器

```bash
dotnet restore app/KZManager.csproj

dotnet publish app/KZManager.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none \
  -o out
```

产物 `out/KZManager.exe`，约 60 MB（单文件自包含，目标机无需装 .NET）。

### 内核

```bash
# 1. 拉取对应版本源码
#    160.0.8195.18 / 6da66569bc29b8d2576d4cff478dc6b92672105b
#    (注：Chromium 160 新增拆分渲染核心 chrome_renderer.dll，打包时需与 chrome.dll 一同部署)

# 2. 打补丁
python kernel/apply_patches.py C:\chromium\src

# 3. 生成构建配置
gn gen out/Default --args="is_official_build=true symbol_level=0 proprietary_codecs=true ffmpeg_branding=Chrome is_component_build=false target_cpu=x64"

# 4. 编译
ninja -C out/Default chrome.dll chrome.exe
```

全量编译约 3 小时（约 51000 个构建步骤）；只改界面层时增量编译约 2–6 分钟。

产物校验：

```bash
python kernel/verify_build.py --dll out/Default/chrome.dll
```

---

## 目录结构

```
.
├── app/                       WPF 管理器源码（C#）
│   ├── KZManager.csproj
│   ├── App.xaml               主题与控件样式
│   ├── MainWindow.xaml        主界面
│   ├── EditDialog.cs          实例编辑（指纹、代理、账号）
│   ├── SmartFingerprint.cs    指纹方案生成
│   ├── FingerprintDiagnostic.cs  一致性诊断
│   ├── ProxyManager.cs        代理池
│   ├── ProxyPrecheck.cs       出口 IP 预检
│   ├── Launcher.cs            启动参数拼装
│   ├── Services.cs            路径 / JSON / 命令行
│   ├── DefaultBrowser.cs      默认浏览器路由注册
│   └── SmartDefault.cs        前台实例识别与链接转发
│
├── kernel/                    Chromium 内核补丁
│   ├── apply_patches.py       93 项补丁，锚点式 + 幂等
│   ├── sidebar/               侧边栏实现（资源文件，按锚点注入）
│   ├── patches_v11.py         代理认证补丁
│   ├── patches_v12.py         WebRTC 补丁
│   ├── verify_build.py        编译产物校验
│   ├── test_patches.py        补丁自测
│   ├── run_browser_regression.py  真实浏览器回归
│   └── CHROMIUM_VERSION       版本基准与验收门禁
│
├── scripts/                   命令行工具
│   ├── node-proxy.py          节点链接 → 本地 SOCKS5（节点库、故障转移）
│   ├── snapshot.py            实例快照（硬链接去重）
│   ├── backup.py              书签 / 配置备份、校验、还原
│   ├── sync-data.py           实例间数据同步
│   ├── sync-menu.py           同步菜单（TUI）
│   ├── autosync.py            定时同步
│   ├── account-sync.py        账号同步
│   ├── sync-server.py         同步服务端
│   ├── set-pref.py            写 Chromium pref（不重算 HMAC，见下注）
│   ├── make_portable_zip.py   便携版打包
│   ├── manager.ps1            旧版 PowerShell 管理器（回退用）
│   └── 账号同步.ps1
│
├── tools/                     开发与运维工具
│   ├── 指纹自检.html            浏览器内实测指纹
│   ├── register-browser.ps1   注册为默认浏览器
│   ├── export-migration.ps1   环境导出
│   ├── import-migration.ps1   环境导入
│   └── patch-icon.py          图标批量处理
│
├── tests/                     测试
│   ├── test_data_integrity.py 克隆 / 快照 / 备份 / 还原 / 同步
│   ├── probe_full.html        回归探针页
│   └── fixtures/              补丁测试用源码片段
│
├── assets/                    图标与资源
├── examples/                  配置样例（OAuth、manager.json）
├── docs/                      详细文档
│   ├── 使用指南.md
│   ├── 项目说明.md
│   └── 内核补丁清单.md
│
├── 启动管理器.bat
├── 同步数据.bat
└── 账号同步.bat
```

---

## 配置说明

### `manager.json`（全局）

| 字段 | 说明 |
|---|---|
| `chromeExe` | 内核路径，便携版用相对路径 `App\chrome.exe` |
| `order` | 实例排序 |
| `theme` | `dark` / `light` |
| `proxyPrecheck` | 启动前做出口 IP 预检 |
| `regionCheck` | 出口国家与实例声明地区比对 |
| `regionCheckBlock` | 不符时拦截启动 |
| `nativeProxyAuth` | 使用内核原生 SOCKS5 账密认证 |
| `uaProfile` | UA 画像：`default` / `chrome-157` / `iOS-safari` / `Android-chrome` |
| `defaultInstance` | 外部链接的兜底实例（前台无浏览器时） |

### `profile.json`（每实例一份）

| 字段 | 说明 |
|---|---|
| `name` | 显示名，同时作为窗口标题 |
| `seed` | 指纹种子，整数 |
| `platform` | `macos` / `linux` / `windows` / `host` |
| `timezone` | IANA 时区，空 = 跟随系统 |
| `lang` | 语言，如 `en-US` |
| `webrtc` | `public` / `strict` / `off` / 自定义 IP |
| `proxy` | 代理地址 |
| `tags` | 彩色标签 |
| `accounts` | 绑定的平台账号列表 |

---

## 命令行工具

```bash
# 节点
python scripts/node-proxy.py start --node "vless://..." --port 10801

# 快照
python scripts/snapshot.py create --from 实例A --name 基线模板
python scripts/snapshot.py restore --name 基线模板 --to 实例B --new-seed

# 备份
python scripts/backup.py save --from 实例A
python scripts/backup.py restore --from 20261109-165000 --to 实例A --what bookmarks

# 数据同步
python scripts/sync-data.py --from A --to B,C --what all

# 写 pref（不重算 Chromium 的 HMAC；对受保护 pref 的改动可能被 Chrome 重置，
# 需要改受保护项时请用浏览器界面，或只改 webrtc. 这类不受 HMAC 保护的 pref）
python scripts/set-pref.py --profile "<实例>\Data\Default" --set webrtc.ip_handling_policy disable_non_proxied_udp
```

---

## 默认浏览器路由

Windows 只能指定一个默认浏览器，而本项目有几十个实例共用同一个 `chrome.exe`。
系统把链接交给 `chrome.exe` 时不会带 `--user-data-dir`，无法自己判断该进哪个实例。

本项目的做法：让管理器接管 http/https 处理，链接先交给
`KZManager.exe --route-url "<url>"`，由它决定落点，再用**显式
`--user-data-dir`** 启动 chrome。目标实例已在运行时，chrome 会把 URL 转发过去，
在原有窗口里开一个新标签页，不会新开浏览器窗口。

落点规则：

| 顺序 | 条件 | 结果 |
|---|---|---|
| 1 | 前台窗口就是某个实例的浏览器 | 用这个实例 |
| 2 | 前台不是浏览器，且记录的实例正在运行 | 用记录的实例 |
| 3 | 只有一个实例在运行 | 用它 |
| 4 | 多个在运行但无记录 | 取**最近活跃**的（History/Cookies 最新） |
| 5 | 记录的实例没在运行 | 仍然按它启动 |
| 6 | 以上都没有 | `defaultInstance` → 实例列表第一个 |

> **前提**：系统的 http/https 处理程序必须指向 `KZManager.exe`。
> 运行 `KZManager.exe --set-default` 会自动把当前生效的 ProgId 改指向路由器；
> Windows 的 UserChoice 有哈希保护改不了，但它指向的 ProgId 的启动命令可以改，
> 所以默认应用设置不需要手动调整。
>
> 同时开着多个实例时，建议让管理器保持运行——它每 0.7 秒记录一次前台实例，
> 这样规则 2 才能命中；管理器没开时会退到规则 4 的"最近活跃"推断。

第 2 条是关键：点链接的那一刻前台往往不是浏览器，所以管理器在后台持续记录
"最后用过的实例"并落盘（`_state/last-instance.txt`），路由进程读回这份记录。
路由进程是独立进程，内存状态留不住，必须持久化。

排查用：

```bash
KZManager.exe --route-debug     # 打印本次决策：前台是谁、记录是谁、最终落点
KZManager.exe --set-default     # 注册为默认浏览器
KZManager.exe --unset-default   # 撤销注册
```

---

## 常见问题

**Q：实例启动后指纹没变化？**
内核没生效。确认 `manager.json` 的 `chromeExe` 指向的是打过补丁的 `chrome.exe`，不是原版 Chrome。

**Q：登录状态会掉？**
先确认内核版本与实例数据匹配。若曾用未打补丁的内核打开过实例，密钥可能已被重置。建议每个实例的数据目录定期用 `snapshot.py` 快照。

**Q：WebRTC 仍然泄漏内网 IP？**
在实例设置里把 WebRTC 切到 `strict` 或 `off`，重启实例。自检页会直接显示泄漏情况。

**Q：编译内核时补丁报 `anchor not found`？**
源码版本不匹配。核对 `kernel/CHROMIUM_VERSION` 里的 commit hash，必须完全一致。

**Q：管理器能连多少个实例？**
实测 50+ 实例同时运行无压力，主要受内存限制（每个实例约 200–400 MB）。

---

## 免责声明

本项目用于**自有账号的批量管理与环境隔离**、自动化测试、指纹识别研究与反欺诈对抗演练。

使用者应自行确保其使用场景符合所在地区的法律法规以及目标网站的服务条款。作者不对因使用本项目产生的任何后果承担责任。

---

## License

[MIT](LICENSE)
