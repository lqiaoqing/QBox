# QBox 2.5.6 单项修复计划 · 远端永久删除后清理接收端本地历史

**交接状态**　待实施。基线为 `develop` 的 `6f709f0`（2.5.5）。按仓库补丁版本规则，下一版预计为 2.5.6。本文已包含复现证据，实施人无需拿到原机器的 work 目录。

## 只做这一件事

用户在电脑 A 永久删除一张速记后，电脑 B 同步并确认该卡已永久删除时，清除 **B 当前 SQLite 资料库中该卡的 `local-history/<cardId>.json`**。其他卡、回收站可还原内容、冲突副本和同步删除标记全部保留。

范围限于新收到并生效的永久删除。已经在旧版本同步完成、此后没有新删除事件的历史残留，本次不追溯清扫。不要增加启动扫描、后台任务、数据库迁移、重试机制、设置项或弹窗。不要修改本机永久删除、旧同步、附件与云端清理、同步协议、冲突裁决或其他验收项。不要顺手处理 R1、R3–R6、S1–S3。

## 先复现，再修改

2.5.5 独立复验使用三个隔离 SQLite 库和同一个 `InMemoryCloudNoteStore`。B 建卡并编辑，A 拉取后移入回收站再永久删除。A 上传，B 连续拉取两次，空端 C 首次接入，B 关闭重开再同步。各轮均为 `Verified`，三端当前卡数均为 0。B 的实测输出如下。

~~~text
B after reboot card=False restore=False visible=0 localHistory=2 readable=True
~~~

桌面服务会在源卡不存在时隐藏历史并拒绝恢复。因此，卡片列表为空、旧 ID 恢复失败、同步返回成功都不能证明历史文件已经清除。

优先在 `tools/QBox.DesktopProbe/NotesSyncProbe.cs` 的现有双端流程中补一个回归用例。复用 `Open`、`Connect` 和内存云，使用独立临时目录及合成正文，保留原有断言。双端足以复现，第三端无需新增为必测。不要接入真实账号或用户资料库。

1. B 在已连接的 SQLite 库通过 `NotesService.Create` 写入唯一正文，再用 `Update` 写第二版。记录卡 ID、旧修订 ID 和 B 的历史文件路径。先断言文件存在且两版正文可读，防止测试从未创建历史。另建一张对照卡并记下其历史文件内容。
2. B 上传，A 拉取。A 对目标卡依次调用 `MoveToTrash`、`DeletePermanentlyWithResult`，再上传。B 调用 `RunConfiguredSyncAsync` 拉取。**先在 2.5.5 上确认失败点是 B 的目标历史文件仍存在。**
3. 修复后用同一用例验证首次同步完成时文件已消失。B 再同步一次并重开同一库，文件仍不存在，原卡不复活，旧修订不能恢复，对照卡及其历史内容不变。直接检查文件，不能只查 `GetLocalCardRevisions` 或用全目录为空作断言。
4. 用对照卡验证普通移入回收站同步后历史仍在，正常还原仍可用。已有 `tests/QBox.Checks/Stage218AutoResolveChecks.cs` 覆盖删除与并发编辑时保留独立副本，继续运行，无需重写整套同步测试。

## 最小实现

生产改动优先集中在 `src/QBox.Notes.Storage/SqliteNoteLibrary.cs`。现有 `SqliteSyncEngine` 调用 `ApplyRemoteBatch`，快进分支通过 `ProjectRevisionNoLock` 移除 `CurrentCards` 中的行。该方法也被迁移等路径调用，且运行在数据库事务内，**不要在这里直接删文件**。

1. 在 `ApplyRemoteBatch` 中只记录本次实际应用的 `Card + Remove` 的卡 ID。普通 `Trash`、仅收到的删除分支、待裁决冲突和重复投递跳过的修订不触发清理。
2. 只有本次事务最终确认该卡永久删除，且 `tx.Commit()` 成功后，才对该 ID 调用现有 `new LocalNoteHistoryStore(_libraryDir).DeleteCardHistoryWithStatus(cardId, out ...)`。同批次最终仍存活的卡不能误删。沿用现有写入顺序，不扫描全部卡或全部历史。
3. 若远端删除经 `AutoResolveConflicts` 才最终胜出，在该事务成功提交后复用同一小段清理逻辑，只处理胜出的原卡 ID。不要改裁决规则，不要清理另建的冲突副本。
4. 复用 `src/QBox.Core/Notes/LocalNoteHistoryStore.cs` 现有的文件缺失处理和占用登记行为。文件占用后的重启重试不在本单。不要再次调用本机永久删除命令或 `PurgeCardLocalContentAndQueueCloudCleanup`，不要为此次清理生成新的上传或云端删除任务。

## 验收与交付

在仓库根目录使用 PowerShell 7。先按同一基线运行新增用例取得失败证据，修改后再跑以下检查。

~~~powershell
pwsh -NoProfile -File scripts/verify.ps1
if ($LASTEXITCODE -ne 0) { throw '仓库验证失败，请记录具体原因' }
dotnet run --project tools/QBox.DesktopProbe -c Release --no-build -- --notes-sync-only
if ($LASTEXITCODE -ne 0) { throw '速记同步探针失败' }
~~~

**本单放行条件**　正常远端永久删除同步后，B 的目标历史文件当轮消失，重复同步和重开不复活。对照卡、普通回收站还原和既有冲突副本行为无回归。不要求复测无关桌面场景或人为锁文件。

按 `AGENTS.md` 完成必要版本与发布记录、桌面打包、版本及启动核对，交付物仅放在 `releases/`。只提交本单改动，保留工作区原有文件。交付时附提交号、候选包路径、两条验证命令结果、B 端历史文件修复前后及重开结果，注明未测项。阶段通过和正式发布分开说明。
