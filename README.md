# TempMonitor V1.0

<p align="center">
  <strong>Fluke TiS55+ 红外热像仪温度监控 &amp; R&amp;S CMW500 LTE RRC 连接状态持续采集系统</strong><br/>
  <em>Continuous Thermal Monitoring (Fluke TiS55+) &amp; R&amp;S CMW500 LTE RRC State Logger — Built with C# / .NET 8 / WinUI 3</em>
</p>

<p align="center">
  <a href="#简体中文">简体中文</a> · <a href="#english">English</a>
</p>

---

<a id="简体中文"></a>
# 简体中文

## 1. 项目概述

**TempMonitor** 是一款面向射频与热测试实验室的 **Windows 11 原生 Fluent (WinUI 3)** 桌面应用，用于在无人值守的长时老化/射频测试中，**每 30 秒同步采集 Fluke TiS55+ 红外热像仪温度数据与 R&S CMW500 综测仪 LTE RRC 连接状态**，自动输出极简规范的 Excel 报告，并仅保留全场温差（`ΔT`）最大的一张热像图。

### 核心特性
- **极简两步操作**：顶部仅保留 `CMW500 VISA 地址` + **`Connect`** + **`Start / Stop`**，默认 30 秒周期自动运行。
- **Windows 11 原生 Fluent 外观**：深色 **Mica Alt** 云母半透明材质、无边框自定义标题栏（`ExtendsContentIntoTitleBar = true`）、左侧 `NavigationView`、统一 `Segoe Fluent Icons` 图标语言，以及全端统一内嵌的琥珀黄温度计 `.ico`。
- **异步解析 + 最大 ΔT 单图保留**：后台异步解析热像图中的最高温/最低温并计算 `ΔT = Temp_MAX - Temp_MIN`，仅在默认目录 **`D:\TempMonitor图`** 保留 `ΔT` 最大的那 **1 张**热像图，其余非峰值图与临时图立即自动删除，避免磁盘膨胀。
- **零依赖裸 TCP SCPI 查询 CMW500**：无需安装 NI-VISA，直接通过 TCP `5025` 端口查询 `SENSe:LTE:SIGNaling1:RRCState?`；`IDLE`（或断连）记为红色 **`断开`**，其余连接态记为绿色 **`连接`**。
- **严格 4 列实时 Excel 输出**：界面表格与 Excel（`.xlsx` + 同步 `.csv` 备份）严格统一为 4 列：`Temp_MAX` | `Temp_MIN` | `ΔT`（动态公式 `=A-B`）| `CMW500连接状态`。
- **内置发行与运行时安全守护（ReleaseGuard）**：无需自建授权服务器，内置 **360 天固定发行有效期** + **启动公共 HTTPS 联网校时（静默失败）** + **单次运行 72 小时单调上限（含休眠累计与安全收尾）** + **win-x64 自包含单 EXE 发布**。

---

## 2. 系统架构与数据流原理

每当 30 秒定时周期到达时，协调器 `TemperatureAcquisitionCoordinator` 并发执行热像采集与 CMW500 信令查询两条流水线，并在后台完成解析、图片筛选与原子写盘：

```text
                       ┌──────────────────────────────────────────┐
                       │    30s DispatcherTimer / Start Trigger    │
                       └────────────────────┬─────────────────────┘
                                            │ 并发调度 (Task)
                  ┌─────────────────────────┴──────────────────────────┐
                  ▼                                                    ▼
┌───────────────────────────────────────────┐       ┌─────────────────────────────────────┐
│        Branch A: Fluke TiS55+ 热像采集      │       │     Branch B: R&S CMW500 SCPI       │
│  1. USB MTP (WPD / MediaDevices v2)       │       │  裸 TCP Socket (Port 5025, NoDelay)  │
│     拉取新 .is2 / .jpg 至系统临时暂存区     │       │  发送: SENSe:LTE:SIGNaling1:RRCState?│
│     或监控回传目录 (Wi-Fi 共享文件夹)       │       └──────────────────┬──────────────────┘
│  2. 后台异步解析 (Task.Run):               │                          │
│     • 原生 C# .is2 (ZIP + Protobuf) 解码   │                          ▼
│     • Windows WinRT OCR 屏幕读数兜底       │         IDLE / OFF / NAV / 超时 → 断开(红)
│  3. 计算 ΔT = Temp_MAX - Temp_MIN         │         CONN / CONNECTED / 其余 → 连接(绿)
└─────────────────────┬─────────────────────┘                          │
                      ▼                                                │
┌───────────────────────────────────────────┐                          │
│       PeakDeltaTImageManager              │                          │
│  if (ΔT > bestDeltaT):                    │                          │
│    删除旧 MaxDeltaT_* -> 写入新峰值图      │                          │
│    到 D:\TempMonitor图                     │                          │
│  始终删除暂存/非峰值原图 (磁盘零冗余)        │                          │
└─────────────────────┬─────────────────────┘                          │
                      └──────────────────────┬─────────────────────────┘
                                             ▼
                  ┌────────────────────────────────────────────────────┐
                  │  WinUI 3 主界面刷新 (KPI 卡片 + 4 列 ListView)      │
                  │  + ExcelTemperatureExporter 原子写入 .xlsx & .csv  │
                  └────────────────────────────────────────────────────┘
```

---

## 3. 核心技术原理详解

### 3.1 Fluke TiS55+ 硬件接口与 `.is2` 双引擎温度提取原理

#### （1）为什么采用“机身自动捕获 + USB MTP / 共享目录”而非 PC 远程指令？
根据 Fluke 官方 TiS55+/TiS75+ 用户手册与 EU Data Act 披露文档：
- TiS55+ **不支持** PC 远程控制命令（`Remote control operations: No`），也**不支持** USB 实时辐射视频流（视频流仅 TiS75+ 支持）。
- TiS55+ 顶部 Mini-USB 口通过标准 **MTP（Media Transfer Protocol / Windows Portable Devices）** 暴露内部存储与 MicroSD 卡，同时支持 Wi-Fi **“保存图像到共享文件夹”** 和机身内置 **Auto Capture（自动捕获，支持 30 秒间隔连续拍摄 `.is2`）**。
- 因此本程序通过 `MediaDevices` v2（`MediaDeviceManager.Instance.GetDevices()`）自动发现 Fluke MTP 设备（按名称/厂商/`VID_0F7E` 优先排序），递归扫描机身与 SD 卡存储并依据 `FullPath|Length|LastWriteTime` 去重，仅下载新产生的热像文件。

#### （2）原生 C# `.is2` 辐射文件解码（`ProtobufLiteReader` + `FlukeIs2Parser`）
Fluke `.is2` 文件本质是一个标准 **ZIP 压缩包**，内部的 `*.gpbenc` 成员为无公开 `.proto` Schema 的 Protobuf 二进制消息。本程序在纯 C# 中实现了无 Schema 的 Protobuf Wire-Format 解析器（支持 Varint、ZigZag `sint`、补码有符号 `int64`、Fixed32/Fixed64 浮点与 Length-Delimited 嵌套子消息），同时兼容两种 Fluke 辐射载荷布局：

1. **`CalTempDataRex.gpbenc`（TiS55+ / TiS75+ / PTi120 新一代架构）**：
   - 解析 `CameraInfo.gpbenc` 获取机型、序列号与探测器分辨率（TiS55+ 为 `256 × 192`）；
   - 解析 `Images/Main/IRImageInfo.gpbenc` 获取拍摄时间戳、发射率、背景温与透过率；
   - 解析 `CalTempDataRex.gpbenc` 字段 `4.4`（0.1 °C 步进的温度查找表 LUT）、字段 `4.11`（行优先有符号相对计数值像素矩阵）以及字段 `7.27`（百倍 °C 内部参考温度）；
   - 通过二分查找定位参考温度在 LUT 中的索引 `searchIdx`，结合零点偏移 `zero = searchIdx + offset`，将每个像素映射为真实摄氏度 `T[i] = LUT[clamp(counts[i] + zero)] / 10.0`，进而统计全画面 `Temp_MAX`、`Temp_MIN`、`Center`、`Avg`。
2. **`Images/Main/IR.data` + `CalibrationData.gpbenc`（Ti300 / Ti480P 等经典架构）**：
   - 读取 `IR.data` 第 0 行零填充 Protobuf 帧头，根据 `rangeNo = 511 - flags` 匹配对应量程的分段二次标定曲线 $\text{counts} = aT^2 + bT + c$；
   - 严格还原 SmartView 在辐射计数域中的发射率与背景反射补偿：
     $$S_{\text{obj}} = \operatorname{round}\!\left(\frac{S_{\text{raw}} - (1 - \varepsilon_{\text{eff}})\cdot \operatorname{round}(S(T_{\text{bg}}))}{\varepsilon_{\text{eff}}}\right)$$
     再通过求根公式反解像素温度并按量程硬限幅。

#### （3）Windows 内置 OCR 屏幕读数兜底（`ScreenOcrService` + `ScreenHudOcrTextParser`）
每张由 TiS55+ 拍摄的 `.is2` 内都包含 `Thumbnails/*.jpg`（仪器 LCD 屏幕截图，直接印有中心温、`最大 xx.x`、`最小 xx.x`）。当遇到纯 `.jpg` 图像、未知固件的 `CalTempDataRex` 变体，或需要与仪器屏幕文字 100% 一致时，程序调用 Windows 内置 WinRT `Windows.Media.Ocr.OcrEngine`（优先简体中文，回退系统语言/英文）识别画面 HUD 文字并用正则提取 `Temp_MAX` / `Temp_MIN`。

---

### 3.2 R&S CMW500 裸 TCP SCPI 与 RRC 状态判定原理

- **无 NI-VISA 依赖**：`Cmw500ScpiClient` 直接使用 .NET `TcpClient`（`NoDelay = true`，默认端口 `5025`，操作超时 4 秒），兼容标准 VISA 字符串（如 `TCPIP0::172.29.0.3::INSTR`、`TCPIP0::169.254.117.127::INSTR`）及裸 `IP[:Port]`。
- **连接检测**：点击 `Connect` 时发送 `*IDN?\n` 确认仪表示份并立即读取当前 RRC 状态。
- **周期状态查询**：每 30 秒发送 `SENSe:LTE:SIGNaling1:RRCState?\n` 并按行读取响应，做大写归一化与严格判定：

| CMW500 原始响应 / 通信状态 | 判定结果 | Excel & 界面显示 | 字体颜色 |
|---|---|---|---|
| `IDLE`（大小写不敏感） | 断开 | **`断开`** | 红色 `#DC2626` |
| `OFF` / `NAV` / 空响应 / TCP 超时断连 | 断开 | **`断开`** | 红色 `#DC2626` |
| `CONN` / `CONNECTED` / `CEST` / 其它活跃态 | 连接 | **`连接`** | 绿色 `#16A34A` |

---

### 3.3 最大 ΔT 单图保留与原子 Excel 报告生成原理

1. **最大 ΔT 单图保留（`PeakDeltaTImageManager`）**：
   - 内存中线程安全维护本次测试会话的 `_bestDeltaT` 与 `_bestSavedImagePath`。
   - 每次异步解析出 `ΔT = Temp_MAX - Temp_MIN` 后：
     - 若 `ΔT > _bestDeltaT`：删除 `D:\TempMonitor图` 中旧的 `MaxDeltaT_*` 文件，写出新的峰值图（如 `MaxDeltaT_9.2C_20261230_180500.jpg`）并更新峰值记录；
     - 无论是否刷新峰值，**立即删除**临时暂存文件或非峰值回传文件，确保目标目录中始终最多只保留 **1 张**最大温差热像图。
2. **原子防损坏 Excel 输出（`ExcelTemperatureExporter`）**：
   - 基于 `ClosedXML` 生成严格 4 列单工作表 `.xlsx`（`Temp_MAX` | `Temp_MIN` | `ΔT` | `CMW500连接状态`），其中 C 列写入真实 Excel 公式 `=IF(AND(ISNUMBER(A2),ISNUMBER(B2)),A2-B2,"--")`；
   - 每次写入先落盘到隐藏临时文件 `.TempReport_*.writing.xlsx`，再通过 `File.Move(..., overwrite: true)` 原子替换，避免写入中途断电损坏工作簿；若主文件被 Excel 锁住占用，自动保存带时间戳的快照并同步写入 UTF-8 BOM `.csv` 备份，确保零数据丢失。

---

### 3.4 ReleaseGuard：360 天固定发行有效期与 72 小时单调守护原理

本机制完全内聚于项目内，**无需授权服务器、无需令牌/公钥/版本登记**：

1. **构建期与正式发布期严格分离（`ReleaseGuard.targets` + `ReleaseStamp`）**：
   - 依据 MSBuild 内置属性 `_IsPublishing == 'true'` 区分普通 `Build/F5` 与正式发布（VS 文件夹发布 / `dotnet publish`）。
   - 正式发布编译前自动运行独立工具 `ReleaseStamp`（与主程序共用同一份 `PublicHttpsUtcClock.cs`），联网读取公共 HTTPS UTC，将 `FormalReleaseUtc` 与 `ExpiresAtUtc`（`+360 天 = 518,400 分钟`）写入程序集 `AssemblyMetadataAttribute`。
   - **硬性约束**：发布阶段联网取时失败直接中止发布（绝不回退本机时间）；`RejectNoBuildProjectPublish` 与 `RejectProjectPublishOnly` 目标强制拒绝 `--no-build` 和 `PublishOnly` 复用旧产物；普通 F5/Build 不联网也不触碰发布目录。
2. **启动前静默联网校时（`ReleaseStartupModuleInitializer` + `PublicHttpsUtcClock`）**：
   - 通过 C# `[ModuleInitializer]` 在 `Main()` 和任何 WinUI 3 窗口构造之前执行校验；
   - 顺序有限回退请求 4 个公共 HTTPS 结构化授时接口：
     1. 淘宝 `https://acs.m.taobao.com/gw/mtop.common.getTimestamp/`
     2. 苏宁 `https://f.m.suning.com/api/ct.do`
     3. Cloudflare `https://www.cloudflare.com/cdn-cgi/trace`
     4. TimeNow `https://time.now/developer/api/timezone/Etc/UTC`
   - 保留系统默认 TLS 证书校验，禁用自动重定向（`AllowAutoRedirect = false`），拒收 `Age > 0` 的缓存响应，单源超时 `2.5s`、总预算 `8s`，不读取任意网站 HTTP `Date` 头。
   - 仅当取时成功且满足 `FormalReleaseUtc <= 网络UTC < ExpiresAtUtc`（且窗口精确等于 360 天）时放行；断网、超时、篡改或到期均直接 `Environment.Exit(0)` **静默退出，无弹窗、不闪窗、不回退本机日期**。
3. **单次 72 小时单调守护与休眠恢复校验（`SessionRuntimeGuard`）**：
   - 启动通过时锁定本次运行上限：`AllowedRunDuration = min(72h, ExpiresAtUtc - startUtc)`（临近 360 天截止自动收敛）。
   - 内部完全依赖硬件单调时钟 `Stopwatch`（`QueryPerformanceCounter`），**手动修改 Windows 系统日期无效**，同进程反复启停任务不重置 72 小时，界面不显示任何倒计时。
   - 通过原生 Win32 API `powrprof.dll!PowerRegisterSuspendResumeNotification` 监听系统睡眠/休眠（`PBT_APMSUSPEND`）与唤醒（`PBT_APMRESUMEAUTOMATIC` / `PBT_APMRESUMESUSPEND`）：
     - 休眠时间计入 72 小时；
     - 唤醒后强制重新联网获取 UTC 并计算真实流逝时间 `max(monotonicElapsed, nowUtc - sessionStartUtc)`；若断网无法确认停顿时长、时钟倒退（>5s）或超过任一上限，立即判定到期。
   - **安全收尾**：到期时立即禁止新采样，等待当前进行中的 MTP 下载 / SCPI 查询 / Excel 写入安全结束，最后刷盘保存 `.xlsx` & `.csv`（有界超时保护），关闭窗口后静默退出；重启软件可重新获得 72 小时窗口，但无法突破固定 360 天截止时间。

---

### 3.5 WinUI 3 单 EXE 打包与无 MSVC 编译修复原理

- **单 EXE 交付**：利用 Windows App SDK 1.7 原生单文件能力（`SelfContained=true`、`WindowsAppSDKSelfContained=true`、`PublishSingleFile=true`、`PublishReadyToRun=true`、`EnableCompressionInSingleFile=true`、`IncludeNativeLibrariesForSelfExtract=true`、`IncludeAllContentForSelfExtract=true`、`PublishTrimmed=false`），并在 `[ModuleInitializer]` 中预先设置 `MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY = AppContext.BaseDirectory`，最终输出目录仅交付 **1 个 `TempMonitor.exe`**（所有 `.pdb` 仅保留在内部 `obj/bin`，发布目录严格排除）。
- **无 C++ MSVC 环境编译修复**：在 `.csproj` 中当 `!Exists('$(VsInstallRoot)\VC\Tools\MSVC')` 时为 `VCInstallPath32`/`VCInstallPath64`/`MsPdbCmfExeFullpath` 赋占位值，避免未安装 VS C++ 工作负载的纯 C# 机器在 Visual Studio 中触发 `GetLatestMSVCVersion` `DirectoryNotFoundException`。

---

## 4. 仓库目录结构

```text
TempMonitor/
├── .github/workflows/release.yml        # GitHub Tag 自动发布工作流
├── .gitignore / .gitattributes          # 过滤 bin/obj/.vs/pdb 等构建产物
├── README.md                            # 中英文双语技术文档
├── doc/
│   └── TempMonitor设置.xlsx              # 报告模板与配置参考
└── src/
    ├── TempMonitor.slnx                 # Visual Studio 解决方案（默认启动 TempMonitor）
    ├── TempMonitor.ico                  # 全程序唯一多分辨率图标（16~256px）
    ├── TempMonitor/                     # WinUI 3 主程序（net8.0-windows10.0.19041.0）
    │   ├── App.xaml / App.xaml.cs
    │   ├── MainWindow.xaml / .cs        # Mica Alt + 自定义标题栏 + NavigationView
    │   ├── Converters/                  # 连接状态红/绿画刷绑定助手
    │   ├── Properties/
    │   │   ├── launchSettings.json      # Unpackaged 调试配置
    │   │   └── PublishProfiles/FolderProfile.pubxml  # VS 单 EXE 文件夹发布配置
    │   ├── ReleaseGuard/                # 360天校时、72h单调守护、ReleaseStamp 与 MSBuild 目标
    │   └── Services/                    # WpdMtpService / ScreenOcrService / AcquisitionCoordinator
    ├── TempMonitor.Core/                # 纯 .NET 8 核心逻辑库（可独立单元测试）
    │   ├── Export/                      # ExcelTemperatureExporter / PeakDeltaTImageManager
    │   ├── Models/                      # TemperatureReading
    │   ├── Parsing/                     # ProtobufLiteReader / FlukeIs2Parser / ScreenHudOcrTextParser
    │   └── Scpi/                        # Cmw500ScpiClient
    └── TempMonitor.Tests/               # xUnit 自动化单元测试（26 项全覆盖）
        ├── FlukeCoreTests.cs
        └── ReleaseGuardTests.cs
```

---

## 5. 使用与编译发布指南

### Fluke TiS55+ 仪器端一次性设置
1. 连接 **15V DC 外接电源**（插电状态下仪器自动禁用自动关机）；
2. 按 `SELECT` → `设置` → `文件格式` → 选择 **`IS2`**；
3. 按 `SELECT` → `捕获设置` → `自动捕获 (Auto Capture)`：间隔设为 **`30 秒`**、图像数设为 **`最大内存`**、手动触发 → 选择 `开始捕获` 并按下主扳机；
4. 通过 Mini-USB 线直连电脑（或通过 Wi-Fi 保存到共享目录 `D:\TempMonitor图`），打开 **TempMonitor**，核对 `CMW500 VISA 地址` 后点击 **`Connect`** → **`Start`** 即可全自动运行。

### 命令行编译、测试与单 EXE 发布

```powershell
cd src

# 1. 运行全部 26 项单元测试
dotnet test TempMonitor.Tests\TempMonitor.Tests.csproj

# 2. 本地 Debug 编译（不联网、不刷新发布目录）
dotnet build TempMonitor\TempMonitor.csproj -p:Platform=x64 -c Debug

# 3. 正式单 EXE 发布（自动联网写入 360 天 HTTPS UTC 印章，可自由指定 -o 输出目录）
dotnet publish TempMonitor\TempMonitor.csproj -p:PublishProfile=FolderProfile
# 或指定任意目录：
dotnet publish TempMonitor\TempMonitor.csproj -c Release -p:Platform=x64 -r win-x64 -o D:\ReleaseOut
```

---

<a id="english"></a>
# English

## 1. Overview

**TempMonitor** is a native **Windows 11 Fluent (WinUI 3 / .NET 8)** desktop application designed for RF and thermal validation laboratories. During unattended long-duration tests, it polls a **Fluke TiS55+ Thermal Imager** and a **Rohde & Schwarz CMW500 Wideband Radio Communication Tester** every **30 seconds**, asynchronously extracts thermal extrema (`Temp_MAX`, `Temp_MIN`, `ΔT`), checks the LTE **RRC State**, writes a clean 4-column Excel report in real time, and retains **only the single thermal image with the largest `ΔT`** in `D:\TempMonitor图`.

### Key Highlights
- **Streamlined Two-Click Workflow**: Top card holds `CMW500 VISA Address` + **`Connect`** + **`Start / Stop`**, running continuously on a 30-second cycle.
- **Native Windows 11 Fluent Design**: Dark **Mica Alt** backdrop (`MicaBackdrop { Kind = MicaKind.BaseAlt }`), borderless custom title bar (`ExtendsContentIntoTitleBar = true`), left `NavigationView`, consistent `Segoe Fluent Icons`, and a single unified amber thermometer `.ico` embedded across Explorer, Taskbar, Alt+Tab, and TitleBar.
- **Async Parsing & Peak-ΔT Single-Image Retention**: Evaluates `ΔT = Temp_MAX - Temp_MIN` on background threads, saves only the single highest-`ΔT` image in `D:\TempMonitor图`, and deletes all non-peak and temporary images immediately.
- **Zero-VISA Bare-TCP SCPI for CMW500**: Communicates directly over raw TCP port `5025` (no NI-VISA installation required) querying `SENSe:LTE:SIGNaling1:RRCState?`; `IDLE` (or offline) logs red **`断开`**, while active connected states log green **`连接`**.
- **Strict 4-Column Excel & UI Table**: Both UI and `.xlsx` (plus companion `.csv` backup) output strictly 4 columns: `Temp_MAX` | `Temp_MIN` | `ΔT` (live formula `=A-B`) | `CMW500连接状态`.
- **Self-Contained ReleaseGuard Protection**: No external license server, tokens, or public keys — embeds a **360-day fixed release window** at formal publish time via public HTTPS UTC, silently verifies network UTC on every launch, enforces a **72-hour monotonic single-run limit** (sleep-aware with safe device/file shutdown), and delivers **1 single self-contained `win-x64` EXE**.

---

## 2. System Architecture & Data Pipeline

```text
                       ┌──────────────────────────────────────────┐
                       │    30s DispatcherTimer / Start Trigger    │
                       └────────────────────┬─────────────────────┘
                                            │ Concurrent Tasks
                  ┌─────────────────────────┴──────────────────────────┐
                  ▼                                                    ▼
┌───────────────────────────────────────────┐       ┌─────────────────────────────────────┐
│       Branch A: Fluke TiS55+ Ingestion    │       │     Branch B: R&S CMW500 SCPI       │
│  1. USB MTP (WPD / MediaDevices v2) pull  │       │  Bare-TCP Socket (Port 5025)        │
│     to temp staging, or Folder Watch      │       │  Query: SENSe:LTE:SIGNaling1:       │
│  2. Background Async Analysis:            │       │         RRCState?                   │
│     • Native C# .is2 (ZIP + Protobuf)     │       └──────────────────┬──────────────────┘
│     • WinRT OCR LCD Thumbnail Fallback    │                          │
│  3. Compute ΔT = Temp_MAX - Temp_MIN      │                          ▼
└─────────────────────┬─────────────────────┘         IDLE / OFF / NAV / Error → 断开 (Red)
                      ▼                               CONN / CONNECTED / Other → 连接 (Green)
┌───────────────────────────────────────────┐                          │
│       PeakDeltaTImageManager              │                          │
│  if (ΔT > bestDeltaT):                    │                          │
│    Remove previous MaxDeltaT_* image      │                          │
│    Write new peak image -> D:\TempMonitor图│                         │
│  Always delete staging / non-peak files   │                          │
└─────────────────────┬─────────────────────┘                          │
                      └──────────────────────┬─────────────────────────┘
                                             ▼
                  ┌────────────────────────────────────────────────────┐
                  │  WinUI 3 Live Update (4 KPI Cards + 4-Col Table)   │
                  │  + ExcelTemperatureExporter Atomic .xlsx & .csv    │
                  └────────────────────────────────────────────────────┘
```

---

## 3. Technical Principles

### 3.1 Fluke TiS55+ Hardware Protocol & Dual-Engine `.is2` Parsing
- **Hardware Interface**: Per Fluke's official TiS55+/TiS75+ documentation, the TiS55+ does **not** expose PC remote control commands or live radiometric USB video streaming (video streaming is TiS75+ only). Instead, it provides on-device **Auto Capture** (e.g., 30-second interval into `.is2` radiometric files) accessible via **USB MTP (WPD)** or **Wi-Fi Shared Folder**. `WpdMtpService` uses `MediaDevices` v2 to detect Fluke devices (`Fluke` / `TiS55` / `VID_0F7E`), recursively enumerate internal storage & MicroSD card, and pull unseen captures into temporary staging.
- **Native C# `.is2` Decoder (`ProtobufLiteReader` + `FlukeIs2Parser`)**: Fluke `.is2` files are ZIP archives containing schema-less Protobuf (`*.gpbenc`) records. TempMonitor decodes both payload generations natively in C#:
  1. **`CalTempDataRex.gpbenc` (TiS55+ / TiS75+ / PTi120)**: Decodes the `4.4` temperature lookup table (tenths of °C), `4.11` signed relative pixel counts, and `7.27` reference temperature (hundredths of °C), mapping every pixel via binary-search zero indexing (`LUT[clamp(counts[i] + zero)] / 10.0`).
  2. **`Images/Main/IR.data` + `CalibrationData.gpbenc` (Ti300 / Ti480P family)**: Reads row-0 protobuf range flags (`511 - flags`), applies SmartView's count-domain emissivity & reflected-background compensation, and inverts piecewise quadratic curves ($\text{counts} = aT^2 + bT + c$).
- **WinRT OCR Fallback (`ScreenOcrService` + `ScreenHudOcrTextParser`)**: Every camera-captured `.is2` embeds `Thumbnails/*.jpg` (an exact capture of the camera's LCD HUD). When reading standalone `.jpg` files or falling back from an unknown firmware variant, Windows' built-in `Windows.Media.Ocr.OcrEngine` parses on-screen Chinese/English readings (`最大`/`MAX`, `最小`/`MIN`, `°C`).

### 3.2 R&S CMW500 Bare-TCP SCPI RRC State Monitoring
- `Cmw500ScpiClient` parses `TCPIP0::<ip>[::<port>]::INSTR` (or plain `host[:port]`) and opens a raw `TcpClient` (`NoDelay = true`, port `5025`, 4s timeout) with zero NI-VISA dependency.
- `Connect` verifies `*IDN?` and fetches initial `SENSe:LTE:SIGNaling1:RRCState?`.
- Every 30 seconds, `SENSe:LTE:SIGNaling1:RRCState?` is normalized: `IDLE`, `OFF`, `NAV`, empty responses, or communication failures resolve to **Red `断开`** (`#DC2626`); active connected states (`CONN`, `CONNECTED`, `CEST`, etc.) resolve to **Green `连接`** (`#16A34A`).

### 3.3 Peak-ΔT Image Retention & Atomic Excel Export
- **`PeakDeltaTImageManager`**: Thread-safely tracks session maximum `ΔT`. Only when a new capture strictly beats `_bestDeltaT` is the prior `MaxDeltaT_*` file removed and the new peak image written to `D:\TempMonitor图`. Every non-peak and staged source image is deleted immediately.
- **`ExcelTemperatureExporter`**: Writes a single-sheet 4-column `.xlsx` (`Temp_MAX`, `Temp_MIN`, `ΔT` via `=IF(AND(ISNUMBER(A2),ISNUMBER(B2)),A2-B2,"--")`, `CMW500连接状态`) to a hidden `.writing.xlsx` temp file and atomically replaces the target with `File.Move(overwrite: true)`. If the workbook is locked open in Excel, a timestamped snapshot and a UTF-8 BOM `.csv` backup are written so zero samples are lost.

### 3.4 ReleaseGuard (360-Day Fixed Validity & 72-Hour Monotonic Limit)
- **Publish-Time Network Stamping (`ReleaseGuard.targets` + `ReleaseStamp`)**: Activated **only** when `_IsPublishing == 'true'` (VS Folder Publish or `dotnet publish`). Runs `ReleaseStamp` using the exact same `PublicHttpsUtcClock` to embed `FormalReleaseUtc` and `ExpiresAtUtc` (`+360 days = 518,400 min`) into `AssemblyMetadataAttribute`. Fails the publish with no local-clock fallback if network UTC is unavailable, and explicitly rejects `--no-build` and `PublishOnly`.
- **Silent Startup UTC Verification (`[ModuleInitializer]` + `PublicHttpsUtcClock`)**: Runs before `Main()` or any UI window is created. Queries four public HTTPS structured time endpoints in sequence (Taobao `mtop.common.getTimestamp`, Suning `ct.do`, Cloudflare `cdn-cgi/trace`, `time.now` UTC) with default OS TLS validation, `AllowAutoRedirect = false`, `Age > 0` cache rejection, 2.5s per-source timeout, and 8s total budget. Exits silently (`Environment.Exit(0)`) if offline, timed out, tampered, or outside `[FormalReleaseUtc, ExpiresAtUtc)`.
- **72-Hour Monotonic Single-Run Guard (`SessionRuntimeGuard`)**: Locks `AllowedRunDuration = min(72h, ExpiresAtUtc - startUtc)` using monotonic `Stopwatch` ticks (immune to local system date changes). Registers native Win32 `powrprof.dll!PowerRegisterSuspendResumeNotification` callbacks so system sleep/hibernation time counts toward the 72h cap and wake-up forces network UTC re-verification. On expiry, blocks new acquisitions, waits cleanly for in-flight MTP/SCPI/Excel I/O, flushes the final `.xlsx`/`.csv`, and exits silently.

### 3.5 Single-EXE WinUI 3 Packaging & No-MSVC VS Compatibility
- Combines Windows App SDK 1.7 `PublishSingleFile=true`, `SelfContained=true`, `WindowsAppSDKSelfContained=true`, `PublishReadyToRun=true`, `EnableCompressionInSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, `IncludeAllContentForSelfExtract=true`, and `PublishTrimmed=false` with `MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY` initialization to deliver **1 single `TempMonitor.exe`** with all `.pdb` files excluded from publish output (retained internally in `obj/bin`).
- Guards `VCInstallPath32`/`VCInstallPath64`/`MsPdbCmfExeFullpath` when `$(VsInstallRoot)\VC\Tools\MSVC` is absent so pure C# Visual Studio installations without the C++ workload build cleanly without `GetLatestMSVCVersion` errors.

---

## 4. Build, Test & Publish

```powershell
cd src

# Run all 26 unit tests (Core parsing, Excel, Peak-ΔT retention, ReleaseGuard boundaries & sleep/resume)
dotnet test TempMonitor.Tests\TempMonitor.Tests.csproj

# Local Debug build (offline, no publish artifacts modified)
dotnet build TempMonitor\TempMonitor.csproj -p:Platform=x64 -c Debug

# Formal single-EXE win-x64 publish (embeds live 360-day public HTTPS UTC window)
dotnet publish TempMonitor\TempMonitor.csproj -p:PublishProfile=FolderProfile
```
