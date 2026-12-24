using QBox.Core.Search;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class ToolCommandChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("工具命令目录支持中英文/拼音检索、收藏置顶与白名单校验", () =>
        {
            True(ToolCommandCatalog.IsRegistered("capture"));
            True(ToolCommandCatalog.IsRegistered("settings"));
            True(!ToolCommandCatalog.IsRegistered("rm -rf /"));
            True(!ToolCommandCatalog.IsRegistered("cmd.exe"));

            var byAlias = ToolCommandCatalog.Search("jietu");
            True(byAlias.Any(c => c.Id == "capture"));

            var pinned = ToolCommandCatalog.Search(null, ["settings", "notes"]);
            Equal("notes", pinned[0].Id == "notes" ? pinned[0].Id : pinned[1].Id);
            True(pinned.Take(2).Select(c => c.Id).ToHashSet().SetEquals(["settings", "notes"]));

            // 取消固定后基础命令仍可检索
            var unpinned = ToolCommandCatalog.Search("设置", []);
            Equal("settings", unpinned.Single().Id);
        });
    }
}
