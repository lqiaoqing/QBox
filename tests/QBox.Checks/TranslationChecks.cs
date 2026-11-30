using QBox.Core.Translation;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static partial class TranslationChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("翻译识别八种语言与目标方向", () =>
        {
            foreach (var pair in new (string Code, string Text)[]
            {
                ("zh-Hans", "中文翻译"), ("en", "This is a test."), ("ja", "本を読みます。"),
                ("ko", "안녕하세요"), ("fr", "Bonjour, comment allez-vous ?"), ("de", "Das ist für dich."),
                ("es", "¡Hola! Buenos días."), ("ru", "Привет мир"), ("en", "123!")
            })
                Equal(pair.Code, LanguageDetector.Detect(pair.Text));
            Equal("en", LanguageDetector.ResolveTargetLanguage("zh-Hans", "auto"));
            Equal("zh-Hans", LanguageDetector.ResolveTargetLanguage("ja", "ja"));
            Equal("fr", LanguageDetector.ResolveTargetLanguage("en", "fr"));
            True(LanguageDetector.IsSingleWordOrShortPhrase("out-of-date"));
            True(LanguageDetector.IsSingleWordOrShortPhrase("don't read"));
            True(!LanguageDetector.IsSingleWordOrShortPhrase("read\n"));
            True(!LanguageDetector.IsSingleWordOrShortPhrase("one two three four"));
            True(!LanguageDetector.IsSingleWordOrShortPhrase("hello!"));
        });
        checks.Run("翻译整理 PDF 断行并保留段落和列表", () =>
        {
            Equal("wordbreak next\r\n\r\n中文换行\r\n- 列表\r\nTITLE\r\n正文".ReplaceLineEndings("\n"),
                LanguageDetector.MergePdfLineBreaks("word-\r\nbreak\nnext\n\n中文\n换行\n- 列表\nTITLE\n正文"));
            Equal("Sentence.\nNext", LanguageDetector.MergePdfLineBreaks("Sentence.\nNext"));
            Equal("foo, bar; baz) next] éclair", LanguageDetector.MergePdfLineBreaks("foo,\nbar;\nbaz)\nnext]\néclair"));
            Equal("中文）下一行", LanguageDetector.MergePdfLineBreaks("中文）\n下一行"));
        });
        checks.Run("翻译生成五种程序员命名", () =>
        {
            var values = NamingConverter.ConvertAll("  The HTTP-request! ");
            Equal(5, values.Count);
            Equal("httpRequest", values["camelCase"]);
            Equal("HttpRequest", values["PascalCase"]);
            Equal("http_request", values["snake_case"]);
            Equal("http-request", values["kebab-case"]);
            Equal("HTTP_REQUEST", values["SCREAMING_SNAKE_CASE"]);
            Equal("userId", NamingConverter.ConvertAll("user  ID")["camelCase"]);
            Equal(0, NamingConverter.ConvertAll("标识符").Count);
        });
        checks.Run("ECDICT 编译支持引用字段、大小写和词形还原", () =>
        {
            var root = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var csv = Path.Combine(root, "ecd.csv");
                var output = Path.Combine(root, "ecd.qdict");
                File.WriteAllText(csv, "word,phonetic,definition,translation,collins,oxford\n"
                    + "study,,study,学习,0,0\nrun,rʌn,\"a \"\"race\"\",\r\nmove\",跑,2,1\ntranslate,,translate,翻译,0,0\n");
                EcdictIndex.BuildFromCsv(csv, output);
                using var dict = new EcdictIndex(output);
                True(dict.TryLookup("RUN", out var entry));
                Equal("a \"race\",\r\nmove".ReplaceLineEndings("\n"), entry!.Definition.ReplaceLineEndings("\n"));
                Equal(2, entry.Collins);
                True(entry.Oxford);
                True(dict.TryLookup("running", out var running) && running?.Word == "run");
                True(dict.TryLookup("studies", out var studies) && studies?.Word == "study");
                True(dict.TryLookup("translated", out var translated) && translated?.Word == "translate");
                True(!dict.TryLookup("unlisted", out _));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
        checks.Run("翻译历史去重、收藏保护及损坏原件保留", () =>
        {
            var root = Directory.CreateTempSubdirectory("qbox-translation-").FullName;
            try
            {
                var path = Path.Combine(root, "history.json");
                File.WriteAllText(path, "broken");
                var store = new TranslationHistoryStore(root, limit: 2);
                Equal("broken", File.ReadAllText(path));
                var result = new TranslationResult("local", "本机", "en", "zh-Hans", "旧译文", null, TimeSpan.Zero, true);
                store.Record("hello", result);
                var first = store.Query().Single();
                store.ToggleFavorite(first.Id);
                store.Record("hello", result with { TranslatedText = "新译文" });
                store.Record("another", result);
                store.Record("newest", result);
                Equal(2, store.Query().Count);
                var favorite = store.Query("新译文", favoritesOnly: true).Single();
                Equal(first.Id, favorite.Id);
                Equal("broken", File.ReadAllText(Directory.GetFiles(root, "*.corrupt").Single()));
                store.ClearUnfavorited();
                Equal(first.Id, new TranslationHistoryStore(root).Query().Single().Id);
                store.Delete(first.Id);
                Equal(0, store.Query().Count);
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }
}
