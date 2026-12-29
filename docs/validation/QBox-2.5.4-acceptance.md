# QBox 2.5.4 实测验收报告

2026-12-26 · 交付物 `releases/2.5.4/QBox.exe`（`FileVersion=2.5.4.0`，`HEAD=bfec1fc`，不含 Rust 引擎）

## 一、环境基线

- **操作系统**：`Microsoft Windows NT 10.0.26100.0`（Windows 11 24H2）
- **显示器**：单屏 `\\.\DISPLAY1 Primary=True {X=0,Y=0,Width=1440,Height=900}`
- **交付物**：`releases/2.5.4/QBox.exe`（`SHA-256: 4654076D54FDF28EE43FC1EBC12D7E5E488077A17E3E12257A2A58A88545BB03`，`HasRustEngine=False`）
- **隔离原则**：所有实测均在独立临时状态目录与独立测试窗口运行，未改动用户正在运行的 `releases/2.5.3/QBox.exe`（PID 9932）或 `%LocalAppData%\QBox`。

---

## 二、本轮实测捕获并修复的两个真实 Win32 缺陷（`85c8760`）

| 缺陷 | 实测复现现象（修复前 `2.5.3`） | 根因 | 修复后实测结果（`2.5.4`） |
|---|---|---|---|
| **真实粘贴 100% 误报 `ClipboardChanged`** | `NativeClipboard.TryWriteText` 返回 `Written`，紧接着 `PasteToWindow` 对 `Receiver-A` 全部返回 `ClipboardChanged`，实收 `""` | `TryWriteText` 与 `WriteEntry` 在 `CloseClipboard()` **之前**读取序列号；Windows 释放剪贴板锁时会合成 `CF_TEXT`/`CF_OEMTEXT`/`CF_LOCALE` 并递增序列号 | 移至 `CloseClipboard()` 之后读取最终序列号：`SN-001`、`IMEI-002`、`ICCID-003` 全部 `Injected`，`Receiver-A.Text = "SN-001IMEI-002ICCID-003"`；序列号冲突时 `Receiver-B.Text = ""` |
| **`OleSetClipboard` 普通复制导致 `Ctrl+2` 无法取词** | 预置普通 `Clipboard.SetText("ORIG-PLAIN-TEXT")` 与 `vscode-editor-data` 均返回 `ClipboardUnrestorable` | WinForms/WPF/VS Code/浏览器等调用 `OleSetClipboard` 时会自动附加 `DataObject` 与 `Ole Private Data` 包装标记，此前被当作不可恢复格式拦截 | 将二者作为可忽略 OLE 包装标记放行，继续严格拒绝 `Embed Source`/`Object Descriptor`/`XML Spreadsheet`/`Biff*`/`CF_ENHMETAFILE`：`PlainPreload` 与 `VsCodeCustom` 均成功抓取 `"QBox 2.5.3 实测验收 Hello"` 并无损还原原剪贴板与 `vscode-editor-data` 格式；`ExcelXmlSpread` 返回 `ClipboardUnrestorable` 且保留 `"ORIG-EXCEL-CELL"` |

---

## 三、全量实测证据

### 1. 真实双外部接收框测试（T04）
- 顺序粘贴：`SN-001` / `IMEI-002` / `ICCID-003` → `Write=Written`，`PasteStatus=Injected`，`Receiver-A.Text = "SN-001IMEI-002ICCID-003"`。
- 冲突拦截：写入 `EXPECTED-OLD` 后外部覆盖为 `EXTERNAL-NEW`，再用旧序列号调用 `PasteToWindow(Receiver-B)` → `Status=ClipboardChanged`，`Receiver-B.Text = ""`（0 字节误贴）。

### 2. 真实选区取词与剪贴板格式保护（T03）
- `[PlainPreload]`：`Grabbed="QBox 2.5.3 实测验收 Hello"`，`Reason=None`，`ClipboardAfter="ORIG-PLAIN-TEXT"`。
- `[VsCodeCustom]`：`Grabbed="QBox 2.5.3 实测验收 Hello"`，`Reason=None`，`ClipboardAfter="ORIG-VSCODE-TEXT"`，`HasVsCodeFormat=True`。
- `[ExcelXmlSpread]`：`Grabbed=null`，`Reason=ClipboardUnrestorable`，`ClipboardAfter="ORIG-EXCEL-CELL"`。
- `[PasswordBlock]`：`Grabbed=<null>`，`Reason=PasswordField`。

### 3. 30 轮剪贴板基准压测（T05 / V04）
- 理论 4K 32bpp DIB 原始大小：`31.64 MiB`（高于单次读取上限 `20.00 MiB`）。
- `[PlainText30]`：`P50=0.23ms`，`P95=2.41ms`，`Save=31.2ms`，`PeakWS=67.4MB`，`InMem=30`，`Reopened=30`。
- `[Png1080p30]`（10.4 KB 合成 1080p PNG）：`P50=23.95ms`，`P95=29.80ms`，`Save=2.5ms`，`PeakWS=72.8MB`，`InMem=30`，`Reopened=30`。
- `[Mixed30]`（文本与 720p PNG 交替）：`P50=5.90ms`，`P95=13.42ms`，`Save=3.3ms`，`PeakWS=74.3MB`，`InMem=30`，`Reopened=30`。

### 4. 冻结查询词检索回归
全部 11 组查询（`Any`、`800Q`、`.code`、`nd`、`Tra`、`chatgpt`、`rtt`、`中文`、`zhongwen`、`zw`、`doubao`）全部命中且首位正确。

### 5. `2.5.1 → 2.5.4` 隔离状态升级与重开
- 启动 `releases/2.5.1/QBox.exe` 正常存活（`Upgrade251Alive=True`）→ 退出。
- 同目录启动 `releases/2.5.4/QBox.exe` 正常存活（`Upgrade254Alive=True`）→ 退出。
- 核对结果：`ClipIntact=True`（`UPG-CLIP-1` 完好）、`PolicyIntact=True`（`translateAllowOnline=false`、`clipboardRetentionDays=365`、`clipboardExcludedApps=["demo"]`、`appearance="dark"` 零重置）。

### 6. 自动化与探针基线
- `scripts/verify.ps1`：退出码 `0`，11 个项目 **0 警告、0 错误**；匹配检查 **685/685**；行为检查 **3186/3186**（含两项 Win32 实测）。
- `QBox.DesktopProbe --clipboard-paste-only`：F01 / F02 / T05 全部通过。

---

## 四、受环境限制未测项（如实标注）

1. **物理多显示器热插拔、混合 DPI 与负坐标**：当前主机为单屏（`1440×900`）。
2. **第三方闭源桌面应用逐项人工点击**：微信、Word、PDF 阅读器内的真实 `Ctrl+2` 手工体验。
3. **安装包（Inno Setup）首次安装、覆盖升级与卸载保留数据**：本轮验证为免安装目录版 `releases/2.5.4/QBox.exe` 隔离升级。
4. **Rust 引擎**：按已确认范围明确不含 `qbox_engine.dll`。

---

## 五、结论

**`2.5.4` 满足可发布实测/使用条件**（`2.5.3` 存在两个影响真实粘贴和 `Ctrl+2` 的关键 Win32 缺陷，已在 `2.5.4` 根治并实测验证通过）。请切换使用 [releases/2.5.4/QBox.exe](file:///d:/QWorkspace/Projects/Tools/QBox/releases/2.5.4/QBox.exe) 替代正在运行的 `2.5.3`。
