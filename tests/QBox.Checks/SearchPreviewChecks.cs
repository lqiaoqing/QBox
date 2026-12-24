using System.Text;
using QBox.Core.Search;
using static QBox.Checks.CheckSuite;

namespace QBox.Checks;

internal static class SearchPreviewChecks
{
    public static void Run(CheckSuite checks)
    {
        checks.Run("开发文件预览识别常见源码、汇编、链接脚本与无扩展名构建文件", () =>
        {
            foreach (var file in new[]
                     {
                         "main.c", "main.h", "app.cpp", "app.hpp", "lib.rs", "main.go",
                         "Main.java", "boot.s", "boot.asm", "flash.ld", "Makefile", "CMakeLists.txt",
                         "Program.cs", "config.yaml", "app.log", "notes.txt", ".editorconfig"
                     })
                True(SearchCategories.IsPreviewableTextFile(@"D:\repo\" + file), $"应识别：{file}");

            True(!SearchCategories.IsPreviewableTextFile(@"D:\repo\app.exe"));
            True(!SearchCategories.IsPreviewableTextFile(@"D:\repo\photo.png"));
        });

        checks.Run("有界文本预览支持 UTF-8、GB18030 中文注释、截断标记与二进制保护", () =>
        {
            // UTF-8 C 代码
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("int main(){}")))
            {
                var (text, truncated, enc) = TextPreviewReader.ReadBoundedTextPreview(ms);
                Equal("int main(){}", text);
                True(!truncated);
                Equal("UTF-8", enc);
            }

            // GB18030 中文注释
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var gbkBytes = Encoding.GetEncoding(54936).GetBytes("/* 中文注释测试 */ int x = 1;");
            using (var ms = new MemoryStream(gbkBytes))
            {
                var (text, truncated, enc) = TextPreviewReader.ReadBoundedTextPreview(ms);
                Equal("/* 中文注释测试 */ int x = 1;", text);
                True(!truncated);
                Equal("GB18030", enc);
            }

            // 超长文件截断
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(new string('A', 5000))))
            {
                var (text, truncated, _) = TextPreviewReader.ReadBoundedTextPreview(ms, maxBytes: 16384, maxChars: 2048);
                Equal(2048, text.Length);
                True(truncated);
            }

            // 二进制保护
            using (var ms = new MemoryStream(new byte[] { 0x4D, 0x5A, 0x00, 0x03, 0x00, 0x00 }))
            {
                var (text, _, enc) = TextPreviewReader.ReadBoundedTextPreview(ms);
                Equal("", text);
                Equal("binary", enc);
            }
        });
    }
}
