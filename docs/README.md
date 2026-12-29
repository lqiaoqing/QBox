# 文档目录

开发从 [DEVELOPING](../DEVELOPING.md) 开始，当前任务和边界见 [ROADMAP](../ROADMAP.md)。以下设计与研究报告保留历史语境，不作为当前开发步骤或授权。

真实机器报告中的个人目录、工作根路径和 SID 已脱敏。`%USERPROFILE%`、`%WORK_ROOT%`、`%QBOX_REPO%`、`%REA_ROOT%` 代表原机器路径占位符，不是仓库依赖。压缩指令 oracle 保持原样；脱敏报告中的原始输入哈希只作溯源，不能视为脱敏后文件的内容哈希。

用户入口为 [项目首页](../README.md)、[使用指南](USER-GUIDE.md) 和 [版本说明](../CHANGELOG.md)。第三方读音表许可见 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)。

日常设计和评审参见 [QBox 产品与开发原则](QBox-PRINCIPLES.md)。下一版交接见 [QBox 2.5.5 三批整改实施计划](plans/QBox-2.5.5-PLAN.md) 和 [验收记录模板](validation/QBox-2.5.5-acceptance-template.md)。

前版范围和复验依据见 [2.5.2 精简与体验恢复实施计划](plans/QBox-2.5.2-PLAN.md) 与 [2.5.4 独立复验](validation/QBox-2.5.4-independent-review.md)。

历史设计参见 [Windows 原生工作台 UI 实施计划](plans/2026-11-19-qbox-workbench-ui.md)。

后续完善界面以 [QBox 界面设计基线、原图与核对清单](ui-baseline/README.md) 为准；0.2.8 尚未确认对齐。

## 日常排查

- [索引性能日志排查指南](INDEX-DIAGNOSTICS.md) · 高内存、磁盘繁忙、文件批量变更后卡顿、日志轮换与反馈

## 发布与验收


- [2026-11-15 全局共享试用版](2026-11-15-全局共享试用版.md)：0.2.3-global.1 独立 EXE、配置与缓存；包含本机全量转换验证和性能边界。
- [2026-11-15 内存优化续作](2026-11-15-内存优化续作.md)：0.2.3 局部名称共享、稀疏 ASCII、前台生命周期及全量结构/速度对照。

- [2026-11-15 内存优化记录](2026-11-15-内存优化.md)：0.2.2 共享索引、路径与应用目录分配；包含索引速度重放边界。
- [2026-11-15 Listary 内存架构对照](2026-11-15-Listary内存架构对照.md)：当前原生后端、查询生命周期、内存指标边界及 QBox 后续优化候选；研究未改产品行为。
- [2026-11-14 搜索补全实施记录](2026-11-14-搜索补全/TASK.md)：0.2.0 实时更新、文件/目录拼音与 0.2.1 中文查询延迟修复。
- [窗口版验证](desktop-validation-2026-11-13.md)
- [索引验证](index-validation-2026-11-13.md)
- [0.1.2 应用检索修复](application-validation-2026-11-14.md)
- [0.1.3 应用全拼增量](application-pinyin-validation-2026-11-14.md)
- [搜索验证](search-validation-2026-11-14.md)

## 历史计划（非当前待办）

- [桌面设计](plans/2026-11-13-desktop-design.md)
- [搜索设计](plans/2026-11-13-search-design.md)
- [搜索实施清单](plans/2026-11-13-search-implementation.md)
- [应用全拼计划](plans/2026-11-14-application-pinyin.md)
- [应用召回修复计划](plans/2026-11-14-application-recall-fix.md)

## 排序与来源研究

这些是离线对照和证据，未全部接入正式版规则。

- [优先级默认表对照](priority-study-2026-11-14.md)
- [优先级计算](priority-computation-2026-11-14.md)
- [优先级编码与注册后缀](priority-codec-and-suffixes-2026-11-14.md)
- [结果键桥接](result-key-bridge-2026-11-14.md)
- [原生优先级键](native-priority-study-2026-11-14.md)
- [上游候选选择与来源](upstream-selection-and-sources-2026-11-14.md)
- [Listary 优先级证据](listary-priority-evidence-2026-11-14.md)
- [NTFS 格式来源](ntfs-format-sources.md)

原始对照数据在 [validation](validation/)，示意图在 [references](references/)。
