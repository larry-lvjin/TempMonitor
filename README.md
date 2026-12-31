# Fluke TiS55+ 温度与 CMW500 RRC 状态持续采集系统 (C# WinUI 3)

基于 Microsoft WinUI 3 (`Microsoft.WindowsAppSDK`) 与 .NET 8 开发的桌面应用程序：
- 面向 **Fluke TiS55+** 红外热像仪，**每 30 秒持续读取温度与热像图**；
- 同步通过裸 TCP SCPI（端口 `5025`，无需 NI-VISA，沿用 `KeepLTEConnect` 通信方案）查询 **R&S CMW500** 的 LTE **RRC State**（`SENSe:LTE:SIGNaling1:RRCState?`）；
- **实时输出 Excel (`.xlsx`) 表格**，严格对齐目标列格式与红/绿状态着色，并同步生成 `.csv` 防丢备份。

## Excel 输出格式

- **Sheet 1（`温度记录`）**：严格按以下 5 列输出：
  | A | B | C | D | E |
  |---|---|---|---|---|
  | `Temp_MAX` | `Temp_MIN` | `ΔT` | `附图` | `CMW500连接状态` |
  - `ΔT` 使用 Excel 动态公式 `=IF(AND(ISNUMBER(A2),ISNUMBER(B2)),A2-B2,"--")` 自动计算温差；
  - `附图` 直接将 `.is2` 内嵌缩略图（或 `.jpg` 图像）嵌入单元格中；
  - `CMW500连接状态`：RRC State 为 `IDLE`（或断连/`OFF`）时写入红色字体 **`断开`**；其余连接态（如 `CONN`）写入绿色字体 **`连接`**。
- **Sheet 2（`详细数据`）**：记录完整时间戳、中心温、均温、RRC 原始返回值、发射率、来源文件名及解析方式。
- **Sheet 3（`统计汇总`）**：包含 `=COUNTA`、`=MAX`、`=MIN`、`=AVERAGE`、`=COUNTIF` 实时公式汇总。

## Fluke TiS55+ 仪器连接与配置说明

依据 Fluke 官方 TiS55+/TiS75+ 手册与规格书：
- TiS55+ 不支持 PC 远程控制或 USB 实时辐射视频流（视频流仅 TiS75+ 支持），其 Mini-USB 接口为 **USB MTP (WPD)** 便携存储协议，同时支持 **Wi-Fi 保存到共享文件夹** 和机身内置 **Auto Capture（自动捕获，支持 30 秒间隔连续拍照）**。
- **仪器端设置**：插上 15V DC 电源（防自动关机）→ `SELECT` → `设置` → `文件格式` 选 **IS2** → `捕获设置` → `自动捕获`（间隔 **30 秒**，图像数 **最大内存**，手动触发 → 开始捕获并按主扳机）。
- **电脑端 3 种模式**：
  1. **USB (MTP) 直连 TiS55+**：每 30 秒自动轮询机身存储/SD 卡拉取最新 `.is2`/`.jpg`；
  2. **共享/本地目录监控（Wi-Fi/SD）**：配合 TiS55+ `Fluke Connect → 保存图像到共享文件夹` 自动推送；
  3. **模拟测试模式 (Demo)**：离线验证 30 秒定时采集、热像附图嵌入与 CMW500 状态导出。

## 编译与运行

```powershell
# 运行全部单元测试
dotnet test TempMonitor.Tests\TempMonitor.Tests.csproj

# 编译 WinUI 3 Release x64 可执行程序
dotnet build TempMonitor\TempMonitor.csproj -p:Platform=x64 -c Release

# 运行程序
.\TempMonitor\bin\x64\Release\net8.0-windows10.0.19041.0\TempMonitor.exe
```
