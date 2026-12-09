# QBox

**双击 Ctrl，找到文件、文件夹或应用。** QBox 是 Windows 桌面工具箱，也可以找回刚复制的内容、截图识字、翻译和整理桌面。

[下载 QBox（Windows x64）](https://github.com/lqiaoqing/QBox/releases) · [使用指南](docs/USER-GUIDE.md) · [反馈问题](https://github.com/lqiaoqing/QBox/issues)

当前源码版本为 1.2.25。如果发布页暂时没有安装包，可使用 [1.2.17 安装包](https://raw.githubusercontent.com/lqiaoqing/QBox/c5585331191fc7d832f6603a65a422bf0c3636af/releases/1.2.17/QBox-Setup-1.2.17-x64.exe)。

![QBox 搜索工作台，在示例资料中搜索「项目」](docs/images/qbox-search.png)

## 一分钟上手

1. **安装。** 运行上面的轻量安装包，从桌面快捷方式或开始菜单打开 QBox。如果安装器提示缺少依赖，先安装微软的 [.NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)，再回到安装器重新检测。
2. **准备文件搜索。** 首次使用时，按提示建立索引。用于读取磁盘的后台任务可能请求管理员权限。
3. **开始搜索。** 双击 `Ctrl`，输入文件名的一部分，例如「会议」或文件名的拼音首字母。用上下键选中结果，按 `Enter` 打开，按 `Esc` 收起。

## 还能做什么

| 想做什么 | 从哪里开始 |
|---|---|
| 找回刚复制的文字、图片或文件 | 按 `Ctrl + 反引号` 打开剪贴板历史，可搜索和置顶 |
| 截图、遮挡敏感信息、提取图片文字 | 按 `Ctrl + 1`，框选区域后在工具栏选择标注、马赛克、OCR 或贴图 |
| 翻译一段文字 | 选中文字后按 `Ctrl + 2`，也可以打开「翻译」后粘贴文字 |
| 收拾桌面，放上便签或待办 | 打开「桌面整理」，点「一键整理桌面」，也可随时点「恢复桌面」 |

![QBox 桌面整理页，可一键整理、添加组件和保存布局](docs/images/qbox-desktop.png)

上述快捷键是默认值，可以在对应功能的设置里修改。更多操作见 [使用指南](docs/USER-GUIDE.md)。

## 更新与反馈

- **更新软件**：QBox 在托盘运行时会自动检查正式版。发现新版后，点 Windows 通知即可打开更新入口，或右键托盘图标选择「产品更新」。也可在「设置 → 通用 → 关于 QBox」手动检查。点「下载并安装」后，QBox 会在安装完成时重新打开。使用 1.2.20 或更早版本时，可从托盘退出 QBox 后运行新版安装包。原有设置和桌面布局会继续使用。
- **反馈问题**：请附上 QBox 版本、Windows 版本和复现步骤。截图请先遮挡私人文件路径和剪贴板内容。[提交反馈](https://github.com/lqiaoqing/QBox/issues)
- [版本说明](CHANGELOG.md) · [开发指南](DEVELOPING.md) · [参与贡献](CONTRIBUTING.md) · [MIT 许可证](LICENSE)
