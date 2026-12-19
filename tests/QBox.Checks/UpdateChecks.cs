using System.Text.Json;
using QBox.Core.Updates;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class UpdateChecks
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Manifest(string version, string? extra = null, long size = 3627570, string? sha = null) =>
        $$"""{"version":"{{version}}","tag":"v{{version}}","file":"QBox-Setup-{{version}}-x64.exe","size":{{size}},"sha256":"{{sha ?? Sha}}"{{extra}}}""";

    private static string Release(string version, string? body, string? name = "QBox 2.0 正式发布",
        string digest = "sha256:" + Sha, string? tag = null, bool prerelease = false, bool draft = false,
        string url = "https://github.com/lqiaoqing/QBox/releases/download/v2.0.0/QBox-Setup-2.0.0-x64.exe")
    {
        var tagName = tag ?? $"v{version}";
        var escapedBody = body == null ? "null" : JsonSerializer.Serialize(body);
        var escapedName = name == null ? "null" : JsonSerializer.Serialize(name);
        return $$"""
            {"tag_name":"{{tagName}}","name":{{escapedName}},"body":{{escapedBody}},
             "draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
             "assets":[{"name":"QBox-Setup-{{version}}-x64.exe","browser_download_url":"{{url}}","size":3627570,"digest":"{{digest}}"}]}
            """;
    }

    private static ProductUpdateInfo? ParseManifest(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ProductUpdateReader.ReadLatestManifest(document.RootElement);
    }

    private static ProductUpdateInfo? ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ProductUpdateReader.ReadPublishedUpdate(document.RootElement);
    }

    public static void Run(CheckSuite checks)
    {
        checks.Run("更新清单：合法安装包与可选标题/日期/摘要解析，异常摘要字段忽略", () =>
        {
            var longTitle = new string('长', 41);
            var longDescription = new string('长', 161);
            var highlights = $$"""
                "title":" QBox\n2.0\t正式发布 ","publishedAt":"2026-12-19T08:00:00+08:00",
                "highlights":[
                  {"title":"全新快捷轮盘","description":"长按 Ctrl，快速访问常用功能。"},
                  {"title":"   ","description":"空标题"},
                  {"title":"{{longTitle}}","description":"正文"},
                  {"title":"标题过长","description":"{{longDescription}}"},
                  {"title":"缺少正文"},
                  {"title":123,"description":"数字标题"},
                  null,
                  "字符串"
                ]
                """;
            var manifest = Manifest("2.0.0", "," + highlights);
            var update = ParseManifest(manifest);
            True(update != null, "合法清单未被识别");
            Equal(new Version(2, 0, 0), update!.Version);
            Equal("https://github.com/lqiaoqing/QBox/releases/download/v2.0.0/QBox-Setup-2.0.0-x64.exe",
                update.DownloadUri.ToString());
            Equal(3627570L, update.Size);
            Equal(Sha, update.Sha256);
            Equal("QBox 2.0 正式发布", update.Title);
            Equal("2026-12-19T08:00:00+08:00", update.PublishedAt);
            Equal(1, update.Notes.Length);
            Equal(new ProductUpdateHighlight("全新快捷轮盘", "长按 Ctrl，快速访问常用功能。"), update.Notes[0]);
            Equal("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0", update.ReleaseUri.ToString());

            // 旧版清单缺少可选字段仍可识别，四参数构造保留兼容。
            var legacy = ParseManifest(Manifest("1.3.55"));
            True(legacy != null && legacy.Title == null && legacy.PublishedAt == null && legacy.Notes.Length == 0);
            Equal("https://github.com/lqiaoqing/QBox/releases/tag/v1.3.55", legacy!.ReleaseUri.ToString());
            var constructed = new ProductUpdateInfo(new Version(2, 0, 0), new Uri("https://example.test/a.exe"), 10, Sha);
            True(constructed.Notes.Length == 0 && constructed.Title == null);
            Equal("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0", constructed.ReleaseUri.ToString());

            // 异常标题、日期与摘要类型忽略，不影响合法安装包识别。
            var weird = ParseManifest(Manifest("2.0.0",
                ",\"title\":\"   \",\"publishedAt\":\"not-a-date\",\"highlights\":{\"title\":\"x\"}"));
            True(weird != null && weird.Title == null && weird.PublishedAt == null && weird.Notes.Length == 0);
            var tooLongTitle = ParseManifest(Manifest("2.0.0", ",\"title\":\"" + new string('长', 81) + "\""));
            True(tooLongTitle != null && tooLongTitle.Title == null);

            // 原有安装包校验规则保持不变。
            True(ParseManifest(Manifest("2.0.0", sha: "sha1:" + Sha)) == null);
            True(ParseManifest(Manifest("2.0.0").Replace("QBox-Setup-2.0.0-x64.exe", "other.exe")) == null);
            True(ParseManifest(Manifest("2.0.0").Replace("\"tag\":\"v2.0.0\"", "\"tag\":\"v2.0.0-beta\"")) == null);
            True(ParseManifest(Manifest("2.0.0", size: 0)) == null);
            True(ParseManifest(Manifest("2.0.0", size: 100L * 1024 * 1024 + 1)) == null);
            True(ParseManifest(Manifest("2.0.0").Replace("\"version\":\"2.0.0\"", "\"version\":\"bad\"")) == null);
        });

        checks.Run("更新清单：摘要最多六条、标题40字与正文160字边界", () =>
        {
            var items = string.Join(",", Enumerable.Range(0, 8).Select(index =>
                $$"""{"title":"更新{{index}}","description":"说明{{index}}"}"""));
            var update = ParseManifest(Manifest("2.0.0", ",\"highlights\":[" + items + "]"));
            True(update != null && update.Notes.Length == 6);
            Equal("更新0", update!.Notes[0].Title);
            Equal("更新5", update.Notes[5].Title);

            var maxTitle = new string('题', 40);
            var maxDescription = new string('文', 160);
            var boundary = ParseManifest(Manifest("2.0.0",
                ",\"highlights\":[" + $$"""{"title":"{{maxTitle}}","description":"{{maxDescription}}"}""" + "]"));
            True(boundary != null && boundary.Notes.Length == 1);
            Equal(maxTitle, boundary!.Notes[0].Title);
            Equal(maxDescription, boundary.Notes[0].Description);

            var overTitle = ParseManifest(Manifest("2.0.0",
                ",\"highlights\":[" + $$"""{"title":"{{maxTitle}}长","description":"正文"}""" + "]"));
            True(overTitle != null && overTitle.Notes.Length == 0);
            var overDescription = ParseManifest(Manifest("2.0.0",
                ",\"highlights\":[" + $$"""{"title":"标题","description":"{{maxDescription}}长"}""" + "]"));
            True(overDescription != null && overDescription.Notes.Length == 0);
        });

        checks.Run("更新说明：GitHub Release 正文按章节回退提取为纯文本摘要", () =>
        {
            const string body = """
                # QBox 2.0 正式发布

                从快速找到一个文件，到随手记录一个想法。

                ## ✨ 全新快捷轮盘

                不用再记住一大串快捷键。

                长按 **Ctrl 0.5 秒**，即可在当前屏幕中央打开快捷轮盘。

                - 集成搜索、剪贴板与截图。

                ## 📝 全新卡片流速记

                随时记录灵感、**代码**、图片和待办事项。

                ## 文件对话框极速跳转

                打开或保存文件时，[不必再逐层寻找](https://example.com)文件夹。
                """;
            var release = ParseRelease(Release("2.0.0", body, "QBox 2.0.0｜快捷轮盘与卡片流速记"));
            True(release != null, "带正文的正式发布未被识别");
            Equal("QBox 2.0.0｜快捷轮盘与卡片流速记", release!.Title);
            Equal(3, release.Notes.Length);
            Equal("全新快捷轮盘", release.Notes[0].Title);
            Equal("不用再记住一大串快捷键。", release.Notes[0].Description);
            Equal("全新卡片流速记", release.Notes[1].Title);
            Equal("随时记录灵感、代码、图片和待办事项。", release.Notes[1].Description);
            Equal("文件对话框极速跳转", release.Notes[2].Title);
            Equal("打开或保存文件时，不必再逐层寻找文件夹。", release.Notes[2].Description);
            Equal("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0", release.ReleaseUri.ToString());

            // 无标题列表回退：冒号拆分标题与正文，缺正文时仅展示标题，最多六条。
            var list = ReleaseNotesParser.Parse("""
                - **全新快捷轮盘**：长按 Ctrl，快速访问常用功能。
                - 卡片流速记: 随手记录灵感。
                - 文件对话框极速跳转
                - 第四项
                - 第五项
                - 第六项
                - 第七项
                """);
            Equal(6, list.Length);
            Equal(new ProductUpdateHighlight("全新快捷轮盘", "长按 Ctrl，快速访问常用功能。"), list[0]);
            Equal(new ProductUpdateHighlight("卡片流速记", "随手记录灵感。"), list[1]);
            Equal(new ProductUpdateHighlight("文件对话框极速跳转", ""), list[2]);
            Equal(new string('长', 40), ReleaseNotesParser.Parse("- " + new string('长', 50))[0].Title);
            Equal(160, ReleaseNotesParser.Parse("- 标题：" + new string('文', 200))[0].Description.Length);
            Equal("a b c", ReleaseNotesParser.NormalizePlainText("a\r\n\tb  c"));
            Equal("纯文本", ReleaseNotesParser.NormalizePlainText("\u0001纯\u0007文本"));
            True(ReleaseNotesParser.Parse(null).Length == 0);
            True(ReleaseNotesParser.Parse("   \n\n").Length == 0);

            // 完整说明链接只按已校验标签构建并限定 QBox 仓库。
            Equal("https://github.com/lqiaoqing/QBox/releases/tag/v2.0.0",
                ProductUpdateReader.BuildReleasePageUri("v2.0.0").ToString());
            Throws<ArgumentException>(() => ProductUpdateReader.BuildReleasePageUri("v2.0.0/../evil"));
            Throws<ArgumentException>(() => ProductUpdateReader.BuildReleasePageUri(""));
        });

        checks.Run("更新说明：无正文回退通用提示，非法来源、标签、摘要与预发布保持拒绝", () =>
        {
            var noBody = ParseRelease(Release("2.0.0", null, null));
            True(noBody != null && noBody.Title == null && noBody.Notes.Length == 0);
            var noName = ParseRelease(Release("2.0.0", null, null));
            True(noName != null);
            using (var document = JsonDocument.Parse(Release("2.0.0", null, null)))
            {
                True(ProductUpdateReader.ReadPublishedReleaseNotes(document.RootElement, new Version(2, 0, 0)) == null);
            }
            True(ParseRelease(Release("2.0.0", "## 更新\n\n内容", prerelease: true)) == null);
            True(ParseRelease(Release("2.0.0", "## 更新\n\n内容", draft: true)) == null);
            True(ParseRelease(Release("2.0.0", "## 更新\n\n内容", tag: "v2.0.1")) == null);
            True(ParseRelease(Release("2.0.0", "## 更新\n\n内容", digest: "sha1:" + Sha)) == null);
            True(ParseRelease(Release("2.0.0", "## 更新\n\n内容",
                url: "https://github.com/other/QBox/releases/download/v2.0.0/QBox-Setup-2.0.0-x64.exe")) == null);
            // 章节超过六条只保留前六条，缺失摘要的清单仍返回合法安装包。
            var many = string.Join("\n\n", Enumerable.Range(0, 8).Select(index => $"## 更新{index}\n\n说明{index}"));
            Equal(6, ReleaseNotesParser.Parse(many).Length);
            var manifest = ParseManifest(Manifest("2.0.0"));
            True(manifest != null && manifest.Notes.Length == 0 && manifest.DownloadUri.AbsoluteUri.StartsWith(
                "https://github.com/lqiaoqing/QBox/releases/download/", StringComparison.Ordinal));
        });

        checks.Run("更新提醒：每个新版本仅自动提示一次并支持锁屏/全屏/忙碌延迟", () =>
        {
            var installed = new Version(1, 3, 55);
            var latest = new Version(2, 0, 0);
            True(UpdatePromptPolicy.ShouldAutoPrompt(installed, latest, null));
            True(UpdatePromptPolicy.ShouldAutoPrompt(installed, latest, "1.3.55"));
            True(!UpdatePromptPolicy.ShouldAutoPrompt(installed, latest, "2.0.0"));
            True(!UpdatePromptPolicy.ShouldAutoPrompt(installed, latest, " 2.0.0 "));
            True(UpdatePromptPolicy.ShouldAutoPrompt(installed, new Version(2, 0, 1), "2.0.0"));
            True(!UpdatePromptPolicy.ShouldAutoPrompt(installed, installed, null));
            True(!UpdatePromptPolicy.ShouldAutoPrompt(installed, new Version(1, 3, 54), null));

            True(!UpdatePromptPolicy.IsBlocked(UpdatePromptBlockers.None));
            foreach (var blocker in new[]
                     {
                         UpdatePromptBlockers.Locked, UpdatePromptBlockers.FullScreen, UpdatePromptBlockers.Screenshot,
                         UpdatePromptBlockers.RadialMenu, UpdatePromptBlockers.HotkeyCapture, UpdatePromptBlockers.ModalOperation
                     })
                True(UpdatePromptPolicy.IsBlocked(blocker));

            var monitor = new UpdatePromptRect(0, 0, 1920, 1080);
            True(UpdatePromptPolicy.IsFullscreenWindow(new(0, 0, 1920, 1080), monitor, null));
            True(UpdatePromptPolicy.IsFullscreenWindow(new(-1, -1, 1921, 1081), monitor, "Chrome_WidgetWin_1"));
            True(!UpdatePromptPolicy.IsFullscreenWindow(new(0, 0, 1920, 1040), monitor, "Chrome_WidgetWin_1"));
            True(!UpdatePromptPolicy.IsFullscreenWindow(new(0, 0, 1920, 1080), monitor, "Progman"));
            True(!UpdatePromptPolicy.IsFullscreenWindow(new(0, 0, 1920, 1080), monitor, "WorkerW"));
            True(!UpdatePromptPolicy.IsFullscreenWindow(new(0, 0, 1920, 1080), monitor, "Shell_TrayWnd"));
        });
    }
}
