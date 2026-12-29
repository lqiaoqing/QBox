using QBox.Core.DialogJump;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class DialogJumpChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("文件对话框模式判定：准确区分打开、另存为与选择文件夹", () =>
        {
            Equal(FileDialogKind.OpenFile, DialogJumpRules.ClassifyDialogKind("打开", "打开(&O)", false));
            Equal(FileDialogKind.OpenFile, DialogJumpRules.ClassifyDialogKind("Open", "&Open", false));
            Equal(FileDialogKind.SaveFile, DialogJumpRules.ClassifyDialogKind("另存为", "保存(&S)", false));
            Equal(FileDialogKind.SaveFile, DialogJumpRules.ClassifyDialogKind("Save As", "&Save", false));
            Equal(FileDialogKind.SaveFile, DialogJumpRules.ClassifyDialogKind("导出报告", "导出(&E)", false));
            Equal(FileDialogKind.SelectFolder, DialogJumpRules.ClassifyDialogKind("选择文件夹", "选择文件夹", false));
            Equal(FileDialogKind.SelectFolder, DialogJumpRules.ClassifyDialogKind("Select Folder", "Select Folder", false));
            Equal(FileDialogKind.SelectFolder, DialogJumpRules.ClassifyDialogKind("浏览", "确定", true));
        });

        checks.Run("文件名保护与动作规则：另存为文件名合法性及主干选区长度", () =>
        {
            True(DialogJumpRules.IsPreservableFileName("2026年度总结.docx"));
            True(DialogJumpRules.IsPreservableFileName("report"));
            True(!DialogJumpRules.IsPreservableFileName(""));
            True(!DialogJumpRules.IsPreservableFileName(@"D:\Example\Reports\"));
            True(!DialogJumpRules.IsPreservableFileName("a/b.txt"));
            True(!DialogJumpRules.IsPreservableFileName("C:test.txt"));

            Equal(8, DialogJumpRules.GetFileNameStemLength("2026年度总结.docx"));
            Equal(6, DialogJumpRules.GetFileNameStemLength("report"));
            Equal(4, DialogJumpRules.GetFileNameStemLength(".env"));

            Equal(DialogJumpFileAction.FillOnly, DialogJumpRules.ParseFileAction(null));
            Equal(DialogJumpFileAction.FillOnly, DialogJumpRules.ParseFileAction("fill"));
            Equal(DialogJumpFileAction.FillAndConfirm, DialogJumpRules.ParseFileAction("open"));
            Equal(DialogJumpRules.ActionFill, DialogJumpRules.NormalizeFileActionSetting("invalid"));
            Equal(DialogJumpRules.ActionOpen, DialogJumpRules.NormalizeFileActionSetting("OPEN"));
        });

        checks.Run("路径标准化与展示名：去除尾部斜杠但保留盘符根目录", () =>
        {
            Equal(@"C:\", DialogJumpRules.NormalizeDirectoryPath(@"C:\"));
            Equal(@"C:\", DialogJumpRules.GetDisplayName(@"C:\"));
            Equal(@"C:\Example\Demo", DialogJumpRules.NormalizeDirectoryPath(@"C:\Example\Demo\"));
            Equal("Demo", DialogJumpRules.GetDisplayName(@"C:\Example\Demo"));
            Equal("", DialogJumpRules.NormalizeDirectoryPath("   "));
        });

        checks.Run("对话框跳转存储：收藏置顶、最近去重截断与原子重载", () =>
        {
            var root = CreateTempDir();
            try
            {
                var store = new DialogJumpStore(root, maxRecent: 5);
                var d1 = Path.Combine(root, "Alpha");
                var d2 = Path.Combine(root, "Beta");
                var d3 = Path.Combine(root, "Gamma");
                var d4 = Path.Combine(root, "Delta");
                var d5 = Path.Combine(root, "Epsilon");
                var d6 = Path.Combine(root, "Zeta");

                store.RecordJump(d1);
                store.RecordJump(d2);
                store.RecordJump(d3);
                store.RecordJump(d4);
                store.RecordJump(d5);
                store.RecordJump(d6);
                // 超过上限 5 时裁剪最旧的 d1
                Equal(5, store.GetRecent().Count);
                Equal(d6, store.GetRecent()[0]);
                True(!store.GetRecent().Contains(d1, StringComparer.OrdinalIgnoreCase));

                // 重复跳转应置顶并去重
                store.RecordJump(d3);
                Equal(5, store.GetRecent().Count);
                Equal(d3, store.GetRecent()[0]);

                // 收藏开关与重载一致性
                True(store.ToggleFavorite(d2));
                True(store.IsFavorite(d2));
                True(store.ToggleFavorite(d4));

                var reloaded = new DialogJumpStore(root, maxRecent: 5);
                Equal(2, reloaded.GetFavorites().Count);
                Equal(d4, reloaded.GetFavorites()[0]);
                Equal(d2, reloaded.GetFavorites()[1]);
                Equal(5, reloaded.GetRecent().Count);
                Equal(d3, reloaded.GetRecent()[0]);

                True(!reloaded.ToggleFavorite(d2));
                True(!reloaded.IsFavorite(d2));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("快选列表合并优先级：资源管理器 → 收藏 → 最近 → 系统默认，且过滤失效目录", () =>
        {
            var root = CreateTempDir();
            try
            {
                var exp1 = Path.Combine(root, "ExplorerOne");
                var exp2 = Path.Combine(root, "ExplorerTwo");
                var fav1 = Path.Combine(root, "FavOnly");
                var rec1 = Path.Combine(root, "RecentOnly");
                var missing = Path.Combine(root, "MissingDir");
                var sys1 = Path.Combine(root, "DesktopMock");

                Directory.CreateDirectory(exp1);
                Directory.CreateDirectory(exp2);
                Directory.CreateDirectory(fav1);
                Directory.CreateDirectory(rec1);
                Directory.CreateDirectory(sys1);

                var store = new DialogJumpStore(root);
                store.ToggleFavorite(exp1); // 已打开且已收藏：应在资源管理器组保留收藏星标，不重复出现在收藏组
                store.ToggleFavorite(fav1);
                store.ToggleFavorite(missing);
                store.RecordJump(exp2);
                store.RecordJump(rec1);
                store.RecordJump(missing);

                var quickList = store.BuildQuickList(
                    [exp1, exp2, missing],
                    directoryExists: Directory.Exists,
                    systemDefaults: [sys1, exp1]);

                Equal(5, quickList.Count);
                Equal(exp1, quickList[0].Path);
                Equal(DialogJumpSource.Explorer, quickList[0].Source);
                True(quickList[0].IsFavorite);

                Equal(exp2, quickList[1].Path);
                Equal(DialogJumpSource.Explorer, quickList[1].Source);
                True(!quickList[1].IsFavorite);

                Equal(fav1, quickList[2].Path);
                Equal(DialogJumpSource.Favorite, quickList[2].Source);
                True(quickList[2].IsFavorite);

                Equal(rec1, quickList[3].Path);
                Equal(DialogJumpSource.Recent, quickList[3].Source);

                Equal(sys1, quickList[4].Path);
                Equal(DialogJumpSource.System, quickList[4].Source);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });

        checks.Run("对话框跳转存储：损坏 JSON 容错不崩溃", () =>
        {
            var root = CreateTempDir();
            try
            {
                File.WriteAllText(Path.Combine(root, "dialog-jump.json"), "{ invalid json");
                var store = new DialogJumpStore(root);
                Equal(0, store.GetFavorites().Count);
                Equal(0, store.GetRecent().Count);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "QBox.DialogJumpChecks." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
