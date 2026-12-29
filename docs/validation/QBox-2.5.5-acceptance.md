# QBox 2.5.5 验收记录

依据[实施计划](../plans/QBox-2.5.5-PLAN.md)及[验收模板](QBox-2.5.5-acceptance-template.md)填写。所有证据均可由独立验证者重跑，未使用真实用户 `%LocalAppData%\QBox` 数据目录，未干预用户现有托盘实例。未实测或受环境限制的场景均如实标记为**未测**或**部分通过**，未推断通过。

## 1. 版本与环境

| 字段 | 填写 |
|---|---|
| 开发人、独立验证人、验证日期 | 开发：Antigravity（按用户指令实施）；独立验证人：待独立复验；日期：2026-12-26 |
| 基线提交、候选提交、分支及工作区差异 | 基线：`bfec1fcd89b67bacd7a72d3cfb70002e002876ab`（2.5.4）；代码完成提交：`efb0ecd87fc13812c6f0c0a9ddcff1dee077b4a5`（S3）；发布元数据提交：`6f709f0`；分支：`develop`（ahead 74，未 push）；未提交项仅本地文档（`docs/README.md`、`docs/QBox-PRINCIPLES.md`、`docs/plans/*`、`docs/validation/*`、`releases - 快捷方式.lnk`） |
| 系统、SDK、显示器、前台输入及注册表权限 | `Microsoft Windows NT 10.0.26100.0`（Windows 11 24H2）；.NET SDK `10.0.401`；单显示器 `\\.\DISPLAY1 1440×900`；无物理双屏/混合 DPI/负坐标环境 |
| 候选文件路径、产品版本、SHA-256、实际 PID | `releases/2.5.5/QBox.exe`；FileVersion `2.5.5.0`；ProductVersion `2.5.5+efb0ecd87fc13812c6f0c0a9ddcff1dee077b4a5`；大小 `5,910,209` 字节；SHA-256 `C26D3F351BCDB1F168DC57F92D436989C8C2E372392C97554AD16AA3D4E69DE6`；不含 `qbox_engine.dll`（`-SkipRust`）；升级冒烟 PID：`2.5.4=30384` → `2.5.5=8416` |
| 隔离数据目录、模拟同步端、备份目标、测试应用版本 | 全部探针与升级冒烟均在系统临时目录创建独立 `--state-directory` 与 `--index-directory`，结束后清理；未接触真实 `%LocalAppData%\QBox` |
| 构建命令、在线审计、检查通过数、跳过及原因 | `scripts/verify.ps1` 退出码 `0`：11 个项目 Release 构建 0 警告 0 错误；匹配检查 **`685/685`**（holdout 0）；行为检查 **`3188/3188`**（含 Win32 接收器与协调器检查）。Rust 引擎按用户确认明确不含（`-SkipRust`） |
| 原版 17 入口通过数、失败名称、日志目录 | 连同新增 `r4-r6` 入口共 **`18/18`** 串行退出码 `0`（见 `work/verify255/results.txt`）：`resources`、`clipboard-paste`、`r4-r6`、`search-preview`、`search-hotkey`、`index-recovery`、`capture-pipeline`、`notes-editor`、`notes-sync`、`desktop-boxes`、`desktop-commands`、`desktop-menu`、`desktop-visuals`、`desktop-organization`、`desktop-rename`、`desktop-gestures`、`update-menu`、`lifecycle` |
| 新增用例命令、退出码及完整日志位置 | `QBox.DesktopProbe --clipboard-paste-only`（含 R1a、R3a 子进程退出、R5，退出码 `0`）；`QBox.DesktopProbe --r4-r6-only`（含 R4，退出码 `0`）；`QBox.DesktopProbe --clipboard-exit-child`（供 R3a 真实子进程调用）；完整入口结果见 `work/verify255/results.txt` |

## 2. 每批交付记录

每项填写通过、未通过、部分通过、未测或有依据保留。

| 工单 | 必须证明的结果 | 负责人及提交 | 修复前 → 修复后 | 测试命令或证据 | 状态 |
|---|---|---|---|---|---|
| R1a | 索引锁定时停止导出，旧包摘要不变，重试读回 2 条 | 开发：`1167ac2` | 修复前未校验提交结果可能覆盖旧包 → 修复后增加 `ClipboardSaveStatus` / `ClipboardSaveResult`，`FlushSave` 非 `Committed` 时中止导出并保留旧包 | `QBox.Checks` `3187/3187`；`QBox.DesktopProbe --clipboard-paste-only`（锁定 `index.json` 场景）退出码 `0` | 通过 |
| R1b | 选中模块缺失时不覆盖旧包，恢复后 520 条全量及附件一致 | 开发：`1167ac2` | 修复前缺少选中模块时未抛异常（复现：`没有抛出 DirectoryNotFoundException`）→ 修复后 `ExportBackup` 与统一导出 UI 严格校验所选模块存在性 | `tests/QBox.Checks/UnifiedBackupChecks.cs` 纳入 `3188/3188` 全通过 | 通过（全量 520 条+附件大包人工复验待独立验证人补测） |
| R2a | 单删、批删、普通还原，A 待清理与 B 已完成分别计数，C 共享图在 | 开发：`bdcd396` | 修复前永久删除状态与计数不统一 → 修复后增加 `LocalHistoryDeleteStatus`、`IsPendingPurge`、`DeleteCardHistoryWithStatus`、`NotePermanentDeleteResult`、`DeletePermanentlyWithResult`、`EmptyTrashWithResult`，UI 分别统计 `Completed`/`PendingCleanup`/`FailedOrChanged` | `tests/QBox.Checks/LocalNoteHistoryChecks.cs`（锁定 A + B + 共享 C + 重载）纳入 `3188/3188` 通过 | 通过 |
| R2b | 旧 ID 不可恢复，重启清理，空库及远端删除重放无复活 | 开发：`bdcd396` | 修复前可能恢复已删/待清理卡片的历史修订 → 修复后 `GetLocalCardRevisions` 与 `RestoreLocalRevisionAsNewCard` 阻止已删及待清理卡片恢复，覆盖 SQLite、旧同步及离线 `NotesStore` | `LocalNoteHistoryChecks.cs` 重载校验通过；`notes-sync` 探针退出码 `0` | 部分通过（多端远端删除重放需独立环境补测） |
| R3a | 子进程退出后由父进程读回 late 一条，附阻塞与释放时序 | 开发：`c361191` | 修复前退出时未等待后台落盘提交 → 修复后增加 `_acceptingCaptures`、`PrepareShutdownAsync(TimeSpan)`、`ResumeAfterCancelledShutdown()` 与统一 `RequestQuitAsync(Func<bool>?)` | `QBox.DesktopProbe --clipboard-paste-only`（调用 `--clipboard-exit-child` 真实子进程退出探针）退出码 `0` | 通过 |
| R3b | 占用重试、取消退出、再复制、双击退出与模拟更新 | 开发：`c361191` | 修复前托盘退出/设置退出/更新路径不一致 → 修复后统一经 `RequestQuitAsync` 确认提交后再退出或启动更新安装器；取消退出时恢复监听 | `--clipboard-paste-only` 与 `update-menu`、`lifecycle` 探针退出码 `0` | 部分通过（人工双击托盘退出与真实更新包拉起未测） |
| R4a | 快捷窗和工作台草稿 11→11，正常选文填入一次 | 开发：`f693023` | 修复前工作台取词失败时清空已有草稿 → 修复后 `OpenTranslationWorkbench` 将 `preserveExistingWhenEmpty` 透传至 `Present(...)` | `QBox.DesktopProbe --r4-r6-only`（`Unified interactions probe passed (R4)`）退出码 `0` | 通过 |
| R4b | 复杂格式、恢复失败、无选区、密码框、焦点和外部复制 | 开发：`f693023` | 修复前未区分剪贴板恢复失败状态 → 修复后 `SelectionGrabResult` 增加 `bool ClipboardRestored = true` 并在 UI 提示准确恢复状态 | `--r4-r6-only` 退出码 `0` | 部分通过（6 类真实第三方桌面应用手工 `Ctrl+2` 与密码框未测） |
| R5a | 换目标即有继续按钮，确认前后均无误贴，下次粘贴一次 | 开发：`d2782d7` | 修复前 `ShowAtTarget()` 仅更新状态文本，继续按钮未同步显现 → 修复后统一调用 `UpdateQueueBar()` 同步设置 `QueueBar.Visibility` 与 `QueueResumeBtn.Visibility` | `QBox.DesktopProbe --clipboard-paste-only` R5 断言退出码 `0` | 通过 |
| R5b | 慢查询、Esc、失焦、普通回车与图片混合队列 | 开发：`d2782d7` | 保持既有防误贴与队列行为并回归 | `--clipboard-paste-only`（F01/F02/T05/R5）退出码 `0` | 通过 |
| R6a | 空查询三来源及索引加载中非文件结果能实际操作 | 开发：`7d5f265` | 修复前 `CurrentResults` 对非文件来源同样拦截空查询/加载期 → 修复后 `CanActivateDisplayed` 增加 10 参数重载（`allowEmptyQuery`、`requiresIndexReady`），非文件来源放行空查询与加载期 | `tests/QBox.Checks/CoreChecks.cs` 纳入 `3188/3188` 通过 | 通过 |
| R6b | 过期结果、跨源晚到、切库、删项、文件空查询仍被拦截 | 开发：`7d5f265` | 8 参数默认重载保留文件搜索严格拦截；10 参数重载继续校验来源、版本与查询一致性 | `CoreChecks.cs` 与 `685/685` 匹配检查通过 | 通过 |
| S1 | 无效游标清理，排序剩 C、B，R5 精简前后无退化 | 开发：`3263268` | 移除 `ClipboardPasteQueue` 无效 `_currentIndex` 字段与分支及 `BuildMergedText` 包装；队列 UI 改为 `剩余 {remaining} 项`；测试迁移至 `InspectMerge` | `3188/3188` + `--clipboard-paste-only` 退出码 `0` | 通过 |
| S2 | 旧偏好和排序兼容，统计无写入、无漏算，旧接口依赖处理 | 开发：`f555bbc` | 移除无生产调用的 `TogglePinToolCommand`（保留 `PinnedToolCommands` 读取兼容）与死清理 API（`FindCleanableCandidates`/`CleanupCandidates`/`CleanupRebuildableCaches`）；`StorageScanPaths` 增加 `ErrorLogPath` 同时统计 `logs/` 与根目录 `errors.log` 且不扫描 `stateDir` | `tests/QBox.Checks/StorageUsageChecks.cs` 迁移为只读不变性检查，`3188/3188` 通过 | 通过 |
| S3 | 五词唯一高亮，热键跳转与真实占键、释放、重启一致 | 开发：`efb0ecd` | `HotkeyOverviewEntry` 新增 `string? TargetGroupKey = null`，替代中文 `Contains` 匹配跳转；移除常规页重复的手动“刷新状态”按钮（切换自动刷新） | `scripts/verify.ps1` 构建与 `search-hotkey` 探针退出码 `0` | 部分通过（五词高亮人工目检与真实热键占键/释放/重启待独立复验） |

## 3. 真实界面和数据证据

| 应用与版本 | 普通选文实际填入 | 复杂格式与重新粘贴结果 | 快捷窗或工作台 | 证据和结论 |
|---|---|---|---|---|
| 记事本 | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |
| 浏览器 | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |
| VS Code | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |
| 微信 | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |
| Word | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |
| PDF 阅读器 | 未在本轮 2.5.5 手工重测 | 未在本轮 2.5.5 手工重测 | 未测 | 未测 |

- **候选包升级冒烟（便携版 `2.5.4 → 2.5.5`）**：
  - 隔离目录预置 `settings.json`（`autoUpdate=false`、`translateAllowOnline=false`、`clipboardExcludedApps=["demo"]`、`clipboardRetentionDays=365`、`appearance="dark"`）、`clipboard/index.json`（`UPG-CLIP-1`）、`desktop-organization.json`。
  - 先启动 `releases/2.5.4/QBox.exe`（PID `30384`，3 秒存活 `True`）后退出；再同目录启动 `releases/2.5.5/QBox.exe`（PID `8416`，3 秒存活 `True`）后退出。
  - 校验结果：全部策略字段与 `UPG-CLIP-1`、`desktop-organization.json` 完整保留（`UPGRADE_SMOKE_OK`），随后清理临时目录。
- **S1–S3 删除/保留符号清单**：
  - S1 删除：`ClipboardPasteQueue._currentIndex` 及相关分支、`BuildMergedText` 包装；迁移测试至 `InspectMerge`。
  - S2 删除：`TogglePinToolCommand`、`FindCleanableCandidates`、`CleanupCandidates`、`CleanupRebuildableCaches`；保留：`PinnedToolCommands` 读取兼容；新增：`StorageScanPaths.ErrorLogPath`。
  - S3 删除：热键总览中文 `Contains` 跳转分支、常规页冗余手动“刷新状态”按钮；新增：`HotkeyOverviewEntry.TargetGroupKey`。
- **已知环境限制（未测项）**：
  - 物理双屏热插拔、混合 DPI、负坐标窗口定位（本机为单显示器 `1440×900`）。
  - Inno Setup 安装包全新安装 / 覆盖升级 / 卸载数据保留（本轮仅测便携版目录升级）。
  - `qbox_engine.dll`（Rust 引擎）已按用户确认明确不含。
  - 6 款第三方桌面应用本轮 2.5.5 手工 `Ctrl+2` 复测待独立验证人补测。

## 4. 最终签字

| 批次 | 复验人及日期 | 结论 | 未测项、影响范围与复测条件 | 失败时的回退提交或措施 |
|---|---|---|---|---|
| 数据可靠性（R1–R3） | 待独立复验 | 可交复验 | R1 全量 520 条+附件大包人工复验、R2 多端远端删除重放、R3 人工双击退出与真实更新包拉起待补测 | 回退 `1167ac2`、`bdcd396`、`c361191` |
| 真实操作（R4–R6） | 待独立复验 | 可交复验 | 6 类真实桌面应用手工 `Ctrl+2`、密码框与物理双屏未测 | 回退 `f693023`、`d2782d7`、`7d5f265` |
| 实现精简（S1–S3） | 待独立复验 | 可交复验 | S3 五词高亮人工目检与真实热键占键/释放/重启待独立复验 | 回退 `3263268`、`f555bbc`、`efb0ecd` |
| 候选包升级、重开、配置兼容与发布说明 | 开发冒烟通过 / 待独立复验 | 可交复验 | 便携版 `2.5.4→2.5.5` 冒烟通过；Inno Setup 安装包流程未测 | 回退 `6f709f0` 并使用 `releases/2.5.4/QBox.exe` |

**总判断**：**可交复验**（等待独立复验确认后再做正式签收/发布决定）。

- **候选包**：`releases/2.5.5/QBox.exe`（`2.5.5.0`，SHA-256 `C26D3F351BCDB1F168DC57F92D436989C8C2E372392C97554AD16AA3D4E69DE6`，不含 `qbox_engine.dll`）
- **变更提交列表（从基线 `bfec1fc` 起）**：
  1. `1167ac2` — `fix(backup): 导出前校验提交结果与已选模块存在性以保住旧备份包 (R1)`
  2. `bdcd396` — `fix(notes): 统一永久删除结果统计并禁止恢复已删或待清理历史修订 (R2)`
  3. `c361191` — `fix(clipboard): 退出与更新前确认后台落盘提交，支持取消并恢复监听 (R3)`
  4. `f693023` — `fix(translation): 修复工作台取词失败清空草稿并区分剪贴板恢复状态 (R4)`
  5. `d2782d7` — `fix(clipboard): 换目标重唤统一刷新队列栏使继续按钮立即可见 (R5)`
  6. `7d5f265` — `fix(search): 按来源统一 CurrentResults 判定以放行非文件空查询与加载期执行 (R6)`
  7. `3263268` — `refactor(clipboard): 移除无效 _currentIndex 游标与 BuildMergedText 包装 (S1)`
  8. `f555bbc` — `refactor(cleanup): 移除无调用的 TogglePinToolCommand 与旧清理 API 并支持 logs/errors.log 并存统计 (S2)`
  9. `efb0ecd` — `refactor(settings): 热键总览按稳定键跳转并移除冗余手动刷新按钮 (S3)`
  10. `6f709f0` — `chore(release): 交付 2.5.5 三批整改候选版`
- **撤回顺序**：按上述编号 10 → 1 逆序 revert（优先撤回发布元数据与 S3–S1，再按需撤回 R6–R1）。
