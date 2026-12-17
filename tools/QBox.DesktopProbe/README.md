# 前台生命周期探针

运行 `dotnet run --project tools/QBox.DesktopProbe -c Release -- --index-recovery-only` 可在独立状态目录验证异常退出、自动重启、重试上限及取消授权。探针以短命子进程替代提权入口，不扫描磁盘，不触发真实 UAC。

Windows 上从仓库根运行：

```powershell
dotnet run --project tools/QBox.DesktopProbe -c Release -- work/desktop-lifecycle/state
dotnet run --project tools/QBox.DesktopProbe -c Release -- --resources-only
dotnet run --project tools/QBox.DesktopProbe -c Release -- --desktop-commands-only
dotnet run --project tools/QBox.DesktopProbe -c Release -- --desktop-boxes-only
dotnet run --project tools/QBox.DesktopProbe -c Release -- --desktop-menu-only
dotnet run --project tools/QBox.DesktopProbe -c Release -- --search-hotkey-only
```

使用独立状态、屏幕外 STA 窗口和占位图标，实际调用 `MainWindow` 的查询、目录刷新、隐藏/显示及图标队列逻辑。验证内容不变时保留结果行，隐藏输入/刷新不启动查询，唤出使用最新覆盖层，旧图标任务可清空且队列继续可用。报告写入状态目录上一级的 `report.json`。

工作台用例构造 235 条命中，验证展开、续填和切页后仍选中同一目标，切回快捷框后恢复 40 条上限。同目录下还生成快捷搜索、工作台搜索、剪贴板预览和设置的 WPF 渲染图，供检查布局。

探针不创建正式 `App`，不进入其 Startup、热键、托盘、后台工作进程或默认用户状态入口。会只读枚举系统应用并调用 Shell 取测试图标。它不是屏幕渲染、物理输入法/热键、真实卷更新或端到端唤起延迟验收；计时只描述该探针的窗口与结果回填。

测试通过反射驱动内部状态，窗口字段/方法改名时需要同步探针。自动检查中的 `LatestQueryGate`、目录等价和实时视图检查仍独立执行，不由此探针替代。

`--resources-only` 单独验证真实 App.xaml 的资源和程序集名解析，随后立即退出，不进入 Dispatcher/Startup 或正式状态入口。

`--desktop-commands-only` 在独立临时目录验证新建、同名递增、混合扩展名批量改名、复制与移动。真实 Shell 文件操作可能更新系统撤销栈。剪贴板使用进程内数据对象，撤销与重做测试用回调记录系统命令分流，不会执行共享栈上的用户操作。测试包含布局失效、剪贴板替换与滚轮边界。正式桌面验收另需隔离账户验证 Explorer 交错撤销、系统剪贴板、物理滚轮与菜单。

`--desktop-boxes-only` 验证 WPF 格子的过滤、置顶、视图切换、内联改名和空格删除按钮。窗口保持未挂载状态，探针可在已有桌面整理实例时运行。

`--desktop-menu-only` 验证 Windows 右键入口在一键整理与整理子菜单之间切换。探针使用独立的临时注册表项，结束时清理该项。

`--search-hotkey-only` 调用真实的搜索快捷键回调，验证工作台从最小化状态恢复到完整搜索页。
