# QBox 2.5.2 精简与体验恢复验收报告

2026-12-25 · 基线 `10988af67ee053e1e21e7d55093920ab91124c88`（2.5.1） · 当前 HEAD `6cb2abd`（`develop`）

> **发布状态**：按要求**未修改版本号、未打包 `releases/2.5.2`、未推送远端**，等待确认后再决定是否发布正式版。

---

## 一、T01–T11 逐项实施与验收表

| 编号 | 负责人 | 提交 | 复现输入 | 修改前后 | 测试命令与证据 | 未测项 | 回退办法 | 结论 |
|---|---|---|---|---|---|---|---|---|
| **T01** | AI 实施 | `76bc8aa` | 含 `translateAllowOnline=true`、`clipboardExcludedApps=[]`、`clipboardRetentionDays=1` 的旧统一备份包；目标机已设为禁止联网、排除 `demo`、365 天 | **前**：`RestoreBackup` 将 `translateAllowOnline` 覆盖为 `true`（`expected=False, actual=True`），设置页暴露危险恢复按钮且允许导出 `notes-local`。<br>**后**：生产 UI 改为只读「校验备份…」（零 `RestoreBackup` 调用），禁用 `notes-local` 导出；白名单移出联网授权、排除应用、容量与保留期字段。 | `Select-String` 确认 `src/QBox.Desktop` 零 `RestoreBackup` 调用；`UnifiedBackupChecks` T01 用例通过（`3183/3183`） | 人工点击设置页「校验备份…」与禁用态视觉检查 | 维持只读校验入口，不重新打开统一恢复 | **通过（统一恢复已暂停）** |
| **T02** | AI 实施 | `6af3252` | 离线建卡 A（2 版修订 + 共享图 + 独占图）和卡 B（共享图）；回收站还原 A 后再移入回收站并永久删除 | **前**：`DeletePermanently` 返回 `true`，但 `local-history/{cardA}.json` 仍保留 2 版修订（`expected=0, actual=2`），独占图未被回收。<br>**后**：`LocalNoteHistoryStore` 新增 `TryDeleteCardHistory` 与 `RetryPendingPurges`（`.pending-purge.json` 不参与附件引用扫描）；`NotesStore`（`Load`/`DeletePermanently`/`EmptyTrash`）与 `NotesService`（离线/旧同步/SQLite）均在清理孤儿附件前删除历史。 | `LocalNoteHistoryChecks` T02 用例通过（`3184/3184`）：A 历史归零、独占图已删、B 与共享图完好、重开一致 | 真实文件锁定句柄注入与多设备远端永久删除端到端实测 | 异常时暂停永久删除并保留回收站，不自动复活旧备份 | **通过（单元测试）；锁定/远端待补测** |
| **T03** | AI 实施 | `c299dfa` | 预置 `vscode-editor-data` / `Chromium Web Custom MIME Data Format` / `Rich Text Format` / `DataObject` / `XML Spreadsheet` / `Biff12` / `CF_ENHMETAFILE` 及无效目标句柄 | **前**：`TryBackupClipboard` 对任意非白名单注册格式直接返回 `false` 静默空白；`TryReadCopiedText` 遇剪贴板短暂繁忙立即放弃。<br>**后**：对非 GDI/OLE/Excel 的常见附带格式按原始 `HGLOBAL` 字节备份写回（上限 16 MiB）；新增 `ClipboardReadCopyStatus` 在 260ms 内重试 `Busy`，遇 `ThirdPartyOwner`/`SequenceChanged` 立即终止；新增 `GrabWithDiagnosticsAsync` 与状态栏中文提示。 | `TranslationChecks` T03 用例通过（`3185/3185`） | **记事本、浏览器、VS Code、微信、Word、PDF 六类真实桌面应用 `Ctrl+2` 逐项实测** | 若某格式写回异常，将其加入 `IsStrictlyUnrestorableFormat` 拒绝列表 | **部分通过（核心与单测通过，真实六类应用待测）** |
| **T04** | AI 实施 | `ae813e3` | 队列依次入队 A、B、C，发出 A 后切换为按复制时间顺序（C、B、A）；另测 `A + img + B` 合并 | **前**：切换排序后剩余 `B, A`（漏 C 且重发 A）；合并静默跳过图片仅得 `A, B`。<br>**后**：`AdvanceOnSuccess`/`SkipCurrent` 移除已完成/跳过项，保证仅重排未完成项；新增 `InspectMerge` 返回 `SkippedIds`，`OnQueueMergePaste` 遇非文本项中止合并并保留整队。 | `ClipboardChecks` T04 断言通过（`3185/3185`）；`--clipboard-paste-only` 通过 | 两个独立第三方接收框交互式慢查询/切窗/拒收实测 | 如影响普通粘贴，可隐藏队列入口保留普通 Enter | **部分通过（逻辑与探针通过，第三方接收框待测）** |
| **T05** | AI 实施 | `f0f5f1a` | 模拟 `Dispose()` 等待超时（`_disposed=true` 且无 UI 派发）后后台采集任务才完成 `_store.Add` | **前**：`_disposed=true` 跳过 UI 派发且未调用 `FlushSave()`，最后一条记录静默丢失。<br>**后**：`ProcessPendingCaptures` 在 `_disposed` 时直接同步 `FlushSave()`，循环退出时二次兜底刷盘。 | `QBox.DesktopProbe --clipboard-paste-only`：`F01`/`F02`/`T05` 三项全部通过 | 30 轮普通文本 / 4K / 8K 纯 DIB / PNG 混合压测（P50/P95/内存峰值） | 维持 20 MiB 读取上限与 64 MiB 队列上限 | **部分通过（探针通过，30 轮压测待测）** |
| **T06** | AI 实施 | `c9ae68f` | 搜索栏默认显示 4 个单选按钮；文件索引加载中切换至剪贴板/速记/工具命令 | **前**：4 个常驻单选按钮占空间；`_loading` 早退阻塞非文件来源。<br>**后**：`MainWindow.xaml` 改为紧凑 `ComboBox`（`SourceSelector`）+ 非默认态一键「返回文件与应用」；`SearchAsync` 先分派非文件来源。 | `QBox.DesktopProbe --search-preview-only` 通过（0 警告 0 错误） | 人工视觉检查与冻结 NTFS 七类词对比（2.5.1 vs 2.5.2） | 可随时回退 `SourceBar` 布局 | **通过（探针）；冻结词对比待补测** |
| **T07** | AI 实施 | `e0c3011` | 工具命令面板执行「翻译」命令 | **前**：`ExecuteToolCommand("translate")` 传空字符串给拒绝空文本的 `OpenTranslateWithText`。<br>**后**：新增 `OpenTranslateWorkbenchEmpty()` 打开可输入空白翻译工作台；移除右键「固定为常用」入口（保留旧 `PinnedToolCommands` 排序兼容）。 | `QBox.Desktop` Release 0 警告 0 错误 | 人工逐一触发 7 条工具命令验证 | 保留旧设置字段，零数据迁移风险 | **通过（代码/构建）；人工演示待测** |
| **T08** | AI 实施 | `7f3c877` | 显示器匹配时切换已保存布局；5 秒内连续 A→B→C 切换 | **前**：每次正常切换均弹确认框；5 秒合并窗口吞掉相邻撤销点。<br>**后**：仅当 `preview.MissingScreens > 0` 时弹出确认框；显式切换传 `TimeSpan.Zero` 合并窗口保留每个独立撤销点。 | `DesktopOrganizationChecks` T08 断言通过；`--desktop-boxes-only` 通过 | 双屏混合 DPI、热插拔、负坐标实测 | 可恢复切换确认框 | **通过（核心与探针）；多屏待测** |
| **T09** | AI 实施 | `e9c7715` | 设置页「存储空间统计」 | **前**：含多步手动「预览并清理旧日志」按钮与确认框，日志路径固定为 `logs/`。<br>**后**：改为纯只读模块统计（大小/「未知」/时间/取消），对齐实际 `StateDirectory`（若无 `logs/` 子目录）。 | `QBox.Desktop` 0 警告 0 错误；`StorageUsageChecks` 持续通过 | 人工查看访问拒绝与 125% DPI 显示 | 统计本身无写入风险 | **通过（代码/单测）** |
| **T10** | AI 实施 | `6cb2abd` | 连续搜索多个设置项；点击热键总览行跳转 | **前**：旧高亮定时器未取消可能同时亮多组；热键总览无直达按钮。<br>**后**：`BuildSettings` 维护唯一活动高亮（新定位立即恢复旧边框）；热键总览每行新增「前往设置」跳转至对应分类并高亮。 | `QBox.Desktop` 0 警告 0 错误 | 125% 缩放、深浅主题与 Esc 人工交互测试 | 仅 UI 交互调整 | **通过（代码/构建）；人工交互待测** |
| **T11** | AI 核验 | 已有提交（`e762084` / `b3caa84`） | OCR 存速记检查是否隐式联网；富文本降级写入 `设备A 2026-12-24` 后重试 | 核验确认 `OcrWorkbenchWindow.xaml.cs:378` 固定传 `translatedText: null`（无隐式联网、带指纹防重、校验真实返回值）；`NotesEditorProbe.cs:542-560` 已验证降级正文 `设备A 2026-12-24` 在 `RetryWebEditor` 后完整保留。 | `--capture-pipeline-only` 与 `--notes-editor-only` 全部通过（退出码 0） | 真实 OCR 引擎与逆序双图人工验收 | 无需回退 | **通过（探针）** |

---

## 二、全量自动化验证结果（`HEAD = 6cb2abd`）

### 1. `scripts/verify.ps1`
- **构建**：全部 **11 个项目** Release 构建成功（**0 警告、0 错误**）。
- **匹配检查**：**685/685 通过**（留出未执行：0）。
- **行为检查**：**3185/3185 通过**（含 `Win32 接收窗口检查` 和 `Win32 协调器会话检查`，**0 失败、0 跳过**）。
- **退出码**：`0`。

### 2. `QBox.DesktopProbe` 全量 17 项（日志目录：`work/verify252/`）

| 探针 | 退出码 | 结果 |
|---|---|---|
| `resources` | `0` | 通过 |
| `clipboard-paste`（含 F01 / F02 / T05） | `0` | 通过 |
| `search-preview` | `0` | 通过 |
| `search-hotkey` | `0` | 通过 |
| `index-recovery` | `0` | 通过 |
| `capture-pipeline` | `0` | 通过 |
| `notes-editor`（含 F06 / T11） | `0` | 通过 |
| `notes-sync` | `0` | 通过 |
| `desktop-boxes` | `0` | 通过 |
| `desktop-commands` | `0` | 通过 |
| `desktop-menu` | `0` | 通过 |
| `desktop-visuals` | `0` | 通过 |
| `desktop-organization` | `0` | 通过 |
| `desktop-rename` | `0` | 通过 |
| `desktop-gestures` | `0` | 通过 |
| `update-menu` | `0` | 通过 |
| `lifecycle` | `0` | 通过 |

**合计：17/17 全部通过（退出码 0）。**

---

## 三、未测项清单（必须明确标注）

1. **T03 真实六类桌面应用实测**：记事本、浏览器、VS Code、微信、Word、可选文字 PDF 在预置纯文本/HTML/图片/文件/Excel 专用格式下按 `Ctrl+2` 的实际填入与剪贴板恢复结果。
2. **T04 真实双外部接收框交互实测**：慢查询、切窗、失焦、目标关闭、外部复制抢占、控件拒收与合并失败。
3. **T05 30 轮基准压测**：普通文本、4K/8K 纯 DIB、带 PNG、混合复制的锁时长、搜索唤起 P50/P95、峰值内存与重开条数对比。
4. **T02 锁定句柄与多设备远端永久删除实测**：文件被占用时删除提示未清完并在解锁重启后重试、远端删除后同步不复活。
5. **T06/T07/T09/T10 人工桌面与视觉验收**：冻结 NTFS 样例 2.5.1 vs 2.5.2 七类词结果对比、7 条工具命令逐一点测、125% DPI 深浅主题高亮检查。
6. **T08 多显示器实测**：双屏混合 DPI、热插拔、负坐标。
7. **候选 exe 安装与升级**：新装、2.5.1 覆盖升级、旧库读取、退出重启与卸载保留数据（因尚未打包 `releases/2.5.2`）。

---

## 四、是否满足发布条件结论

- **自动化与工程基线**：**满足**（11 项目 0 警告 0 错误，匹配 685/685，行为 3185/3185，桌面探针 17/17 全部退出码 0，无任何跳过或弱化断言；T01 危险统一恢复已隔离，T02 本地历史与独占图残留已修复）。
- **正式发布放行（2.5.2）**：**暂不满足直接发布条件（建议先出内部候选包完成真实桌面验收）**。原因：按 `QBox-2.5.2-PLAN.md` 放行规则，T01–T05 须补齐真实 Windows 桌面交互证据（尤其是 T03 六类应用 `Ctrl+2` 实测、T04 第三方接收框实测、T05 30 轮基准及候选 exe 覆盖升级）。未经您确认，**未修改版本号、未打包 `releases/2.5.2`、未推送远端**。
