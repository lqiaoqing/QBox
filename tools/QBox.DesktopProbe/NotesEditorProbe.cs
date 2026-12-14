using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Wpf;
using QBox.Desktop;
using QBox.Core.Notes;

internal static class NotesEditorProbe
{
    private static object Field(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static object? Call(object instance, string method, params object[] args) =>
        instance.GetType().GetMethod(method)!.Invoke(instance, args);

    public static int Run()
    {
        var app = new ProbeApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/QBox;component/WarmTheme.xaml") });
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await CheckEditor(app); app.Shutdown(0); }
            catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
        });
        return app.Run();
    }

    private static async Task CheckEditor(Application app)
    {
        // 直接加载正式编辑控件，使用独立笔记及浏览器目录，不启动主程序的索引或剪贴板监听。
        var root = Path.GetFullPath(Path.Combine("work", "notes-probe", Guid.NewGuid().ToString("N")));
        var assembly = typeof(MainWindow).Assembly;
        var service = Activator.CreateInstance(assembly.GetType("QBox.Desktop.Notes.NotesService")!,
            [Path.Combine(root, "notes"), app.Dispatcher, (Action<Exception>)Console.Error.WriteLine, null, null, null, null])!;
        var composer = (FrameworkElement)Activator.CreateInstance(assembly.GetType("QBox.Desktop.Notes.NoteComposerControl")!,
            [service, false, false, null, null])!;
        var editor = Field(composer, "_editor");
        var window = new Window { Content = composer, Title = "QBox 速记隔离回归", Width = 860, Height = 430 };
        window.Show();
        try
        {
            for (int i = 0; i < 300 && !(bool)Field(editor, "_webReady"); i++) await Task.Delay(50);
            if (!(bool)Field(editor, "_webReady")) throw new TimeoutException("WebView2 未就绪");
            var web = (WebView2)Field(editor, "_webView");
            async Task<JsonElement> Js(string code)
            {
                var result = await web.ExecuteScriptAsync("(()=>{const ed=document.querySelector('#wysiwyg'),s=getSelection();" + code + "})()");
                return JsonSerializer.Deserialize<JsonElement>(result);
            }
            async Task Set(string md)
            {
                Call(editor, "SetMarkdown", md);
                Call(editor, "FocusEditor", true);
                await Task.Delay(100);
            }
            async Task Send(string method, object data)
            {
                await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input." + method, JsonSerializer.Serialize(data));
                await Task.Delay(80);
            }
            Task Type(string text) => Send("insertText", new { text });
            Task Key(string key, int modifiers = 0) => Send("dispatchKeyEvent",
                new { type = "keyDown", key, modifiers, code = key, text = key == "Enter" ? "\r" : "",
                    windowsVirtualKeyCode = key switch { "Tab" => 9, "Enter" => 13, "Escape" => 27, "Backspace" => 8, _ => 90 } });
            async Task Paste(string text, string html = "", bool plain = false)
            {
                // 合成浏览器剪贴板事件，避免覆盖用户剪贴板。
                await Js("const a=" + JsonSerializer.Serialize(new {text,html,plain}) + """
                    ,d=new DataTransfer();
                    d.setData('text/plain',a.text);
                    if(a.html)d.setData('text/html',a.html);
                    if(a.plain)ed.dispatchEvent(new KeyboardEvent('keydown',{key:'V',ctrlKey:true,shiftKey:true,bubbles:true}));
                    ed.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:d}));
                    """);
                await Task.Delay(80);
            }
            async Task Expect(string expected)
            {
                for (var i = 0; i < 40; i++)
                {
                    if (((string)Call(editor, "get_CurrentMarkdown")!).TrimEnd() == expected.TrimEnd()) return;
                    await Task.Delay(25);
                }
                throw new InvalidDataException($"预期 {expected}，实际 {Call(editor, "get_CurrentMarkdown")}");
            }
            async Task<double[]> Position(string selector)
            {
                var point = await Js($"const b=document.querySelector('{selector}').getBoundingClientRect();return [b.x+b.width/2,b.y+b.height/2]");
                return point.Deserialize<double[]>() ?? throw new InvalidDataException(selector);
            }
            Task Mouse(string type, double[] at, int buttons = 0) => Send("dispatchMouseEvent",
                new { type, x=at[0], y=at[1], buttons, button = type=="mouseMoved" && buttons==0 ? "none" : "left", clickCount=1 });
            async Task Drag(string cell, int grip, string destination)
            {
                await Mouse("mouseMoved", await Position(cell));
                var handle = await Position($"#table-tools button:nth-child({grip})");
                var target = await Position(destination);
                await Mouse("mousePressed", handle, 1);
                await Mouse("mouseMoved", target, 1);
                await Mouse("mouseReleased", target);
            }
            await Set("1. a\n2. b");
            await Key("Tab");
            await Expect("1. a\n   1. b");
            await Key("Tab", 8);
            await Expect("1. a\n2. b");
            await Key("z", 2);
            await Expect("1. a\n   1. b");
            await Set("4. A\n   - B\n     - [x] C\n       1. D\n          - E\n5. F");
            await Type("Z");
            await Expect("4. A\n   - B\n     - [x] C\n       1. D\n          - E\n5. FZ");
            await Set("- a\n- b\n- c");
            await Js("const t=ed.querySelectorAll('.list-text');s.setBaseAndExtent(t[2].firstChild,1,t[1].firstChild,0)");
            await Key("Tab");
            await Expect("- a\n  - b\n  - c");
            await Set("ABC");
            await Key("Enter",8);
            Call(editor,"ExecuteCommand","ordered",null!);
            await Task.Delay(90);
            await Type("XYZ");
            await Expect("ABC\n1. XYZ");
            await Set("- aa\n  - bb\n- cc");
            await Js("const t=ed.querySelectorAll('.list-text');s.setBaseAndExtent(t[0].firstChild,0,t[2].firstChild,2)");
            Call(editor, "ExecuteCommand", "bold", null!);
            await Expect("- **aa**\n  - **bb**\n- **cc**");
            Call(editor, "ExecuteCommand", "highlight", "green");
            await Expect("- ==[green]**aa**==\n  - ==[green]**bb**==\n- ==[green]**cc**==");
            Call(editor,"ExecuteCommand","clear",null!);
            await Expect("- aa\n  - bb\n- cc");
            await Set("1. a\n   - child\n2. b");
            await Js("s.collapse(ed.querySelector('.list-text').firstChild,1)");
            await Key("Enter");
            await Type("z");
            await Expect("1. a\n   - child\n2. z\n3. b");
            await Set("1. a\n2. b");
            Call(editor,"SetMode",true);
            await Task.Delay(120);
            await Key("Tab");
            await Expect("1. a\n   1. b");
            await Key("Tab",8);
            await Expect("1. a\n2. b");
            Call(editor,"SetMode",false);
            await Task.Delay(120);
            await Set("上方");
            Call(editor,"ExecuteCommand","divider",null!);
            await Task.Delay(90);
            await Type("下方");
            await Expect("上方\n---\n下方");

            await Set("");
            var popup = (Popup)Field(composer, "_insertPopup");
            popup.IsOpen = true;
            await Task.Delay(100);
            var grid = (UniformGrid)((StackPanel)((Border)popup.Child).Child).Children[2];
            grid.Children[18].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            await Type("A");
            await Key("Tab");
            await Type("B");
            await Key("Enter");
            await Type("X|Y");
            await Expect("| A | B |  |\n| --- | --- | --- |\n|  | X\\|Y |  |\n|  |  |  |");
            await Key("Escape");
            await Type("正文");
            await Expect("| A | B |  |\n| --- | --- | --- |\n|  | X\\|Y |  |\n|  |  |  |\n正文");
            await Set("表格");
            Call(editor, "ExecuteCommand", "table", "2x2");
            await Task.Delay(140);
            await Type("a");
            await Key("Tab");
            await Type("b");
            await Key("Tab");
            await Type("c");
            await Key("Tab");
            await Type("d");
            await Key("Tab");
            await Type("e");
            await Key("Enter");
            await Type("f");
            await Expect("表格\n| a | b |\n| --- | --- |\n| c | d |\n| e |  |\n| f |  |");
            await Set("| A | B |\n| --- | ---: |\n| X\\|Y | Z |");
            await Js("s.collapse(ed.querySelectorAll('td')[1].firstChild,1)");
            Call(editor,"SetMode",true);
            await Task.Delay(140);
            Call(editor,"SetMode",false);
            await Task.Delay(140);
            await Type("K");
            await Expect("| A | B |\n| --- | ---: |\n| X\\|Y | ZK |");
            await Set("| A | B |\n| --- | ---: |\n| a | b |\n| x | y |");
            await Drag("td",1,"tbody tr:last-child td");
            await Expect("| A | B |\n| --- | ---: |\n| x | y |\n| a | b |");
            await Drag("th",2,"th:last-child");
            await Expect("| B | A |\n| ---: | --- |\n| y | x |\n| b | a |");
            Call(composer, "Submit");
            var disk = File.ReadAllText(Directory.GetFiles(Path.Combine(root,"notes","cards"), "*.md").Single());
            var saved = NoteMarkdownParser.ParseBlocks(disk).Single(b => b.Kind == NoteBlockKind.Table);
            if (saved.TableRows![1][0] != "y" || saved.ColumnAlignments![0] != "right") throw new InvalidDataException("表格落盘回读失败");

            await Set("");
            await Paste("A\tB\r\nX|Y\tZ\r\n");
            await Expect("| A | B |\n| --- | --- |\n| X\\|Y | Z |");
            await Key("Enter");
            await Paste("new\tword\tthird\n1\t2\t3");
            await Expect("| A | B |  |\n| --- | --- | --- |\n| new | word | third |\n| 1 | 2 | 3 |");
            await Key("z",2);
            await Expect("| A | B |\n| --- | --- |\n| X\\|Y | Z |");
            await Set("");
            await Paste("a\nb","<p><b>a</b></p><ul><li>b<ul><li><a href='https://example.com'>url</a></li></ul></li></ul><script>bad()</script>");
            await Expect("**a**\n- b\n  - [url](https://example.com)");
            await Set("");
            await Paste("plain","<strong>plain</strong>",true);
            await Expect("plain");
            await Send("imeSetComposition",new {text="zhongwen",selectionStart=8,selectionEnd=8});
            await Type("中文");
            await Expect("plain中文");
            Console.WriteLine("列表、表格拖动、双视图、粘贴、撤销、组合输入及文件回读通过");
        }
        finally { Call(composer, "Detach"); window.Close(); }
    }
}
