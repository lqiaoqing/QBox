using QBox.Core.Search;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class PathNavigationChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("路径导航解析支持盘符、空格中文、引号、环境变量与行号且不误伤普通查询", () =>
        {
            // 七组冻结查询与普通词绝不能被识别为路径模式
            foreach (var normal in new[] { "Any", "800Q", ".code", "nd", "Tra", "chatgpt", "rtt", "tracker" })
                True(!PathNavigationParser.TryParse(normal).IsPathQuery, $"普通查询不应进入路径模式：{normal}");

            var lineTarget = PathNavigationParser.TryParse(@"D:\Project\trackerSystem.c:1280");
            True(lineTarget.IsPathQuery);
            Equal(@"D:\Project\trackerSystem.c", lineTarget.ExpandedPath);
            Equal(1280, lineTarget.LineNumber);

            var quoted = PathNavigationParser.TryParse("\"C:\\测试 目录\\file.c\":42:7");
            True(quoted.IsPathQuery);
            Equal(@"C:\测试 目录\file.c", quoted.ExpandedPath);
            Equal(42, quoted.LineNumber);
            Equal(7, quoted.ColumnNumber);

            var envTarget = PathNavigationParser.TryParse(@"%USERPROFILE%\");
            True(envTarget.IsPathQuery);
            True(!envTarget.ExpandedPath.Contains('%'));

            Equal(@"C:\", PathNavigationParser.GetParentDirectory(@"C:\Windows\"));
            Equal(null, PathNavigationParser.GetParentDirectory(@"C:\"));
        });
    }
}
