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
        var pressure = assembly.GetType("QBox.Desktop.IndexPressure")!;
        long Resume(long previous, long now, int memory, int disk) =>
            (long)pressure.GetMethod("ResumeTime")!.Invoke(null, [previous, now, memory, disk])!;
        bool Merge(int count, long bytes, bool busy, long quiet) =>
            (bool)pressure.GetMethod("CanMerge")!.Invoke(null, [count, bytes, busy, quiet])!;
        if (Resume(0,100,93,0)!=20100 || Resume(0,100,50,92)!=20100 ||
            Resume(20100,101,50,20)!=20100 || Merge(40000,0,true,20000) ||
            Merge(10000,0,false,500) || !Merge(10000,0,false,15000) ||
            !Merge(500,33554432,false,16000) || Merge(9999,0,false,60000))
            throw new InvalidOperationException("压力退让或恢复阈值异常");
        var service = Activator.CreateInstance(assembly.GetType("QBox.Desktop.Notes.NotesService")!,
            [Path.Combine(root, "notes"), app.Dispatcher, (Action<Exception>)Console.Error.WriteLine, null, null, null, null, false])!;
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
            var insertButton = (Button)((Popup)Field(composer,"_insertPopup")).PlacementTarget;
            var caption = (TextBlock)((StackPanel)insertButton.Content).Children[1];
            if (!caption.IsVisible) throw new InvalidDataException("宽窗口未显示插入文字");
            window.Width = 460;
            await Task.Delay(150);
            if (caption.IsVisible) throw new InvalidDataException("窄窗口未折叠插入按钮");
            var submit = (Button)Field(composer,"_submitButton");
            if (Math.Abs(submit.TranslatePoint(new Point(), insertButton).Y)>3)
                throw new InvalidDataException("窄窗口工具栏仍然换行");
            window.Width = 860;
            await Task.Delay(150);
            if (!caption.IsVisible) throw new InvalidDataException("拉宽后未恢复插入文字");

            // 走真实卡片的只读文档，检查高亮应用后正文、待办和表格仍能独立命中。
            const string content = "发布前检查 **检查** #开发\n- [ ] 检查\n| 项目 | 备注 |\n| --- | --- |\n| 检查 | 数据 |";
            var card = new NoteCard("sample",content,["开发"],[],"工作台",false,false,DateTimeOffset.Now,DateTimeOffset.Now,true,true,false);
            foreach (var (query,expected) in new[]{("检查",4),("fbqjc",1),("#开发",1),("",0)})
            {
                var view = (Border)Activator.CreateInstance(assembly.GetType("QBox.Desktop.Notes.NoteCardControl")!,
                    [card,service,false,false,false,null,null,null,null,null,false,null,query])!;
                var body = ((StackPanel)view.Child).Children.OfType<StackPanel>().Single();
                var doc = body.Children.OfType<RichTextBox>().Single().Document;
                var hits = 0;
                for (var pos = doc.ContentStart; pos!=null; pos = pos.GetNextContextPosition(System.Windows.Documents.LogicalDirection.Forward))
                    if (pos.GetPointerContext(System.Windows.Documents.LogicalDirection.Forward)==System.Windows.Documents.TextPointerContext.Text &&
                        pos.Parent is System.Windows.Documents.Run run && run.Background?.ToString()=="#FFFFD57B") hits++;
                if (hits!=expected) throw new InvalidDataException($"搜索 {query} 高亮次数 {hits}，预期 {expected}");
            }

            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(240, 100, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[240*100*4], 960);
            var imagePath = (string)Call(service, "SaveBitmapAttachment", bitmap)!;
            var originalImage = $"![示例]({imagePath})";
            var thumb = (System.Windows.Media.Imaging.BitmapImage)Call(service,"LoadThumbnail",imagePath,120)!;
            if (thumb.PixelWidth!=120 || thumb.PixelHeight!=50 || !ReferenceEquals(thumb,Call(service,"LoadThumbnail",imagePath,120)))
                throw new InvalidOperationException("图片缩略图解码或复用失败");
            await Set(originalImage);
            for (var wait=0;wait<30 && !(await Js("return ed.querySelector('img').naturalWidth===240")).GetBoolean();wait++)
                await Task.Delay(60);
            await Mouse("mouseMoved",await Position("img"));
            await ClickAt(await Position("[data-img=plus]"));
            await Expect($"![示例|288]({imagePath})");
            await RoundTrip();
            if (NoteMarkdownParser.ParseBlocks((string)Call(editor,"get_CurrentMarkdown")!).First().ImageWidth != 288)
                throw new InvalidDataException("卡片图片宽度未识别");
            if ((await Js("return ed.querySelector('img').offsetWidth")).GetInt32()!=288)
                throw new InvalidDataException("图片宽度切换源码后丢失");
            await Mouse("mouseMoved",await Position("img"));
            var gripPoint = await Position(".img-grip");
            await Mouse("mousePressed",gripPoint,1);
            gripPoint[0]-=80;
            await Mouse("mouseMoved",gripPoint,1);
            await Mouse("mouseReleased",gripPoint);
            await Expect($"![示例|208]({imagePath})");
            await Key("z",2);
            await Expect($"![示例|288]({imagePath})");
            var center = await Position("img");
            await Send("dispatchMouseEvent",new {type="mouseWheel",x=center[0],y=center[1],deltaX=0,deltaY=-120,modifiers=2});
            await Expect($"![示例|317]({imagePath})");
            await Js("ed.querySelector('[data-img=fit]').click()");
            await Expect($"![示例|100%]({imagePath})");
            var imageMd = (string)Call(editor,"get_CurrentMarkdown")!;
            if (NoteMarkdownParser.ParseBlocks(imageMd).First().ImageWidth != 0 ||
                NoteMarkdownParser.ExtractInlineImagePaths(imageMd).Single()!=imagePath)
                throw new InvalidDataException("图片宽度或附件路径回读失败");
            await Js("ed.querySelector('[data-img=reset]').click()");
            await Expect(originalImage);
            Console.WriteLine("图片缩放、拖动、撤销、适宽、重置与附件路径回读通过");
            await Set("1. 一级\n   - 二级\n     - [ ] 待办\n     - [x] done");
            var offsets = await Js("""
                return [...ed.querySelectorAll('input')].map(x=>{
                  const a=x.getBoundingClientRect(), b=x.nextElementSibling.getClientRects()[0];
                  return Math.abs(a.y+a.height/2-b.y-b.height/2);
                });
                """);
            if (offsets.GetArrayLength()!=2 || offsets.EnumerateArray().Any(n=>n.GetDouble()>1))
                throw new InvalidDataException("待办首行偏移 "+offsets);
            const string table = "| A | B | C |\n| --- | --- | --- |\n| D | E | F |\n| G | H | I |";
            async Task RoundTrip()
            {
                Call(editor,"SetMode",true);
                await Task.Delay(130);
                Call(editor,"SetMode",false);
                await Task.Delay(130);
            }
            async Task ClickAt(double[] xy)
            {
                await Mouse("mousePressed",xy,1);
                await Mouse("mouseReleased",xy);
            }
            foreach(var xy in new[]{"[t.right+6,t.bottom-9]","[t.left+20,t.bottom+10]","[t.left+20,t.bottom+38]","[t.right+120,t.bottom-10]"})
            {
                await Set(table);
                await Mouse("mouseMoved",await Position("td"));
                await ClickAt((await Js("const t=ed.querySelector('table').getBoundingClientRect();return "+xy)).Deserialize<double[]>()!);
                await Key("Enter");
                await Type("表后正文");
                await Expect(table+"\n\n表后正文");
                await RoundTrip();
                if (!(await Js("return ed.lastElementChild.matches('p') && ed.lastElementChild.textContent==='表后正文'")).GetBoolean())
                    throw new InvalidDataException("表后正文丢失 "+xy);
            }
            await Set(table);
            var width = (await Js("return ed.querySelector('table').offsetWidth")).GetInt32();
            await Js("s.collapse(ed.querySelector('td').firstChild,1)");
            await Type("测试内容自适应宽度");
            if(width>300 || (await Js("return ed.querySelector('table').offsetWidth")).GetInt32()<=width)
                throw new InvalidDataException("列宽未随内容增长");
            await Set(table);
            await Js("s.collapse(ed.querySelector('td').firstChild,1)");
            Call(editor,"ExecuteCommand","table","2x2");
            await Task.Delay(120);
            await Type("新表");
            const string second = "| 新表 |  |\n| --- | --- |\n|  |  |";
            await Expect(table+"\n\n"+second);
            await Key("Escape");
            await Type("第二张表后的正文");
            await Expect(table+"\n\n"+second+"\n第二张表后的正文");
            await Js("s.collapse(ed.querySelector('p'),0)");
            await Key("Backspace");
            await RoundTrip();
            if ((await Js("return ed.querySelectorAll('table').length")).GetInt32()!=2)
                throw new InvalidDataException("相邻表格合并");
            await Set(table);
            Call(editor,"SetMode",true);
            await Task.Delay(150);
            await Js("s.collapse(document.querySelector('#source').children[2],0)");
            Call(editor,"ExecuteCommand","table","2x2");
            await Task.Delay(110);
            await Type("新表");
            await Expect(table+"\n\n"+second);
            Call(editor,"SetMode",false);
            await Task.Delay(130);
            await Set(table);
            async Task Rectangle()
            {
                var end=await Position("td:nth-child(2)");
                await Mouse("mousePressed",await Position("th"),1);
                await Mouse("mouseMoved",end,1);
                await Mouse("mouseReleased",end);
                if ((await Js("return ed.querySelectorAll('.range-cell').length")).GetInt32()!=4)
                    throw new InvalidDataException("矩形选区错误");
            }
            async Task TestClipboard(string action)
            {
                var data=await Js("const d=new DataTransfer(); ed.dispatchEvent(new ClipboardEvent('"+action+"',{bubbles:true,cancelable:true,clipboardData:d}));return [d.getData('text/plain'),d.getData('text/html')]");
                if(data[0].GetString()!="A\tB\nD\tE" || !data[1].GetString()!.Contains("<td>E</td>"))
                    throw new InvalidDataException("剪贴板数据错误 "+data);
            }
            foreach(var (grip,count) in new[]{(1,3),(2,3),(5,9)})
            {
                await Mouse("mouseMoved",await Position("td"));
                await ClickAt(await Position($"#table-tools button:nth-child({grip})"));
                if ((await Js("return ed.querySelectorAll('.range-cell').length")).GetInt32()!=count)
                    throw new InvalidDataException("行列或整表选择失败 "+grip);
                await Key("Escape");
            }
            await Rectangle();
            await TestClipboard("copy");
            await Key("Backspace");
            const string erased="|  |  | C |\n| --- | --- | --- |\n|  |  | F |\n| G | H | I |";
            await Expect(erased);
            await Key("z",2);
            await Expect(table);
            await Rectangle();
            await TestClipboard("cut");
            await Expect(erased);
            await Key("z",2);
            await Expect(table);
            await Rectangle();
            await Paste("11\t12\n21\t22");
            await Expect("| 11 | 12 | C |\n| --- | --- | --- |\n| 21 | 22 | F |\n| G | H | I |");
            await Key("z",2);
            await Expect(table);
            Console.WriteLine("宽窄按钮、待办对齐、表格边界、连续插表、框选、剪切、复制及回读通过");
            await Set("");
            await Paste("甲\n乙\n","<table data-qbox-range='true'><tr><th>甲</th></tr><tr><td>乙</td></tr><tr><td></td></tr></table>");
            await Expect("| 甲 |\n| --- |\n| 乙 |\n|  |");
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
            var insertPanel = (StackPanel)((Border)popup.Child).Child;
            var menu = (StackPanel)insertPanel.Children[0];
            var picker = (StackPanel)insertPanel.Children[1];
            if (picker.IsVisible || !menu.IsVisible) throw new InvalidDataException("插入菜单未从主列表开始");
            ((Button)menu.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(80);
            if (!picker.IsVisible || menu.IsVisible) throw new InvalidDataException("表格尺寸子菜单未显示");
            var grid = (UniformGrid)picker.Children[1];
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
            await Set(table+"\n\n"+second);
            await Mouse("mouseMoved",await Position("section:last-of-type td"));
            await ClickAt((await Js("const t=ed.querySelectorAll('table')[1].getBoundingClientRect();return [t.left+20,t.bottom+10]")).Deserialize<double[]>()!);
            await Type("落盘检查");
            await Expect(table+"\n\n"+second+"\n落盘检查");
            Call(composer,"Submit");
            var reopened = Directory.GetFiles(Path.Combine(root,"notes","cards"), "*.md").Select(File.ReadAllText).Single(t=>t.Contains("落盘检查"));
            if (NoteMarkdownParser.ParseBlocks(reopened).Count(b=>b.Kind==NoteBlockKind.Table)!=2)
                throw new InvalidDataException("落盘后两张表格未保持独立");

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

            // 待办末字删除与退级/嵌套回归（真实 WebView2 按键）
            async Task AssertTodoDomClean(string label)
            {
                var bad = await Js("""
                    const issues=[];
                    for(const li of ed.querySelectorAll('.todo-item')){
                      const boxes=li.querySelectorAll(':scope > input[type="checkbox"]').length;
                      if(boxes!==1) issues.push(`todo直属框数=${boxes}`);
                      const body=li.querySelector(':scope > .list-text');
                      if(!body) issues.push('todo缺少.list-text');
                      else if(body.querySelector('input[type="checkbox"],ul,ol')) issues.push('todo正文内混入复选框或子列表');
                    }
                    for(const p of ed.querySelectorAll('p')){
                      if(p.querySelector('input[type="checkbox"]')) issues.push('普通段落残留复选框');
                    }
                    return issues;
                    """);
                if (bad.GetArrayLength() > 0)
                    throw new InvalidDataException($"[{label}] 待办DOM异常: {bad}");
            }
            Task DeleteKey() => Send("dispatchKeyEvent",
                new { type = "keyDown", key = "Delete", code = "Delete", windowsVirtualKeyCode = 46 });

            // 1. 两条同级待办，第二条只有一个字：首次退格保留空待办，再退格退出为无框段落。
            await Set("- [ ] 甲\n- [ ] 乙");
            await Js("const b=ed.querySelectorAll('.todo-item .list-text')[1]; s.collapse(b.firstChild,1);");
            await Key("Backspace");
            await AssertTodoDomClean("同级末字首次退格");
            await Expect("- [ ] 甲\n- [ ] ");
            await Key("Backspace");
            await AssertTodoDomClean("同级空待办二次退格退出");
            await Expect("- [ ] 甲\n");

            // 2. 第二条为缩进子项：清空 -> 退一级（单框） -> 退出为无框段落。
            await Set("- [ ] 父\n  - [ ] 子");
            await Js("const b=ed.querySelectorAll('.todo-item .list-text')[1]; s.collapse(b.firstChild,1);");
            await Key("Backspace");
            await AssertTodoDomClean("子项末字首次退格");
            await Expect("- [ ] 父\n  - [ ] ");
            await Key("Backspace");
            await AssertTodoDomClean("子项退级后单框");
            await Expect("- [ ] 父\n- [ ] ");
            await Key("Backspace");
            await AssertTodoDomClean("子项顶层退出无框");
            await Expect("- [ ] 父\n");

            // 3. 清空带子项的父待办：子项只出现一次且勾选状态保持，可继续输入。
            await Set("- [ ] 父\n  - [x] 子");
            await Js("const b=ed.querySelectorAll('.todo-item .list-text')[0]; s.collapse(b.firstChild,1);");
            await Key("Backspace");
            await AssertTodoDomClean("父项清空保留子项");
            await Expect("- [ ] \n  - [x] 子");
            await Type("新");
            await AssertTodoDomClean("清空后继续输入");
            await Expect("- [ ] 新\n  - [x] 子");

            // 4. Delete 键删除末字 & 撤销/重做。
            await Js("const b=ed.querySelectorAll('.todo-item .list-text')[0]; s.collapse(b.firstChild,0);");
            await DeleteKey();
            await AssertTodoDomClean("Delete删除末字");
            await Expect("- [ ] \n  - [x] 子");
            await Key("z", 2);
            await AssertTodoDomClean("撤销恢复父项");
            await Expect("- [ ] 新\n  - [x] 子");

            // 5. 选中本行文字删除 & 普通无序列表复查。
            await Js("const b=ed.querySelectorAll('.todo-item .list-text')[0]; const r=document.createRange(); r.selectNodeContents(b); s.removeAllRanges(); s.addRange(r);");
            await Key("Backspace");
            await AssertTodoDomClean("选中行内文字删除");
            await Expect("- [ ] \n  - [x] 子");

            // 6. 插入日期（排版正文 / 待办 / 表格单元格 / 选区替换 / 源码模式 / 单步撤销重做）。
            await Set("记录：");
            await Js("const p=ed.querySelector('p'); s.collapse(p.firstChild,3);");
            Call(editor, "ExecuteCommand", "date", "2026-12-24");
            await Expect("记录：2026-12-24");
            await Key("z", 2);
            await Expect("记录：");
            await Key("y", 2);
            await Expect("记录：2026-12-24");

            // 选区替换
            await Js("const p=ed.querySelector('p'); const r=document.createRange(); r.setStart(p.firstChild,3); r.setEnd(p.firstChild,13); s.removeAllRanges(); s.addRange(r);");
            Call(editor, "ExecuteCommand", "date", "2026-12-25");
            await Expect("记录：2026-12-25");

            // 待办内插入日期
            await Set("- [ ] ");
            await Js("const b=ed.querySelector('.todo-item .list-text'); s.collapse(b,0);");
            Call(editor, "ExecuteCommand", "date", "2026-12-24");
            await AssertTodoDomClean("待办内插入日期");
            await Expect("- [ ] 2026-12-24");

            // 表格单元格内插入日期
            await Set("| A | B |\n| --- | --- |\n|  |  |");
            await Js("s.collapse(ed.querySelectorAll('td')[0],0);");
            Call(editor, "ExecuteCommand", "date", "2026-12-24");
            await Expect("| A | B |\n| --- | --- |\n| 2026-12-24 |  |");

            // 源码模式插入日期
            await Set("源码 ");
            Call(editor, "SetMode", true);
            await Task.Delay(120);
            await Js("const src=document.querySelector('#source'); const first=src.firstElementChild.firstChild; s.collapse(first,3);");
            Call(editor, "ExecuteCommand", "date", "2026-12-24");
            await Expect("源码 2026-12-24");
            Call(editor, "SetMode", false);
            await Task.Delay(120);
            await Expect("源码 2026-12-24");

            Console.WriteLine("列表、表格拖动、双视图、粘贴、撤销、组合输入及文件回读通过");

            // 7. 基础编辑器降级路径：保留草稿、输入文本并插入日期后内容完整。
            var activateFallback = editor.GetType().GetMethod("ActivateFallbackTextBox", BindingFlags.Instance | BindingFlags.NonPublic)!;
            activateFallback.Invoke(editor, [Enum.Parse(editor.GetType().Assembly.GetType("QBox.Desktop.Notes.NoteWebEditorFailureReason")!, "ReadyTimeout"), "模拟超时"]);
            var isFallback = (bool)editor.GetType().GetProperty("IsFallbackActive")!.GetValue(editor)!;
            if (!isFallback) throw new InvalidDataException("降级后未进入基础编辑器模式");
            Call(editor, "SetMarkdown", "设备A ");
            var fallbackBox = (TextBox)Field(editor, "_fallbackBox");
            fallbackBox.CaretIndex = fallbackBox.Text.Length;
            Call(editor, "ExecuteCommand", "date", "2026-12-24");
            var fallbackText = (string)Call(editor, "get_CurrentMarkdown")!;
            if (fallbackText != "设备A 2026-12-24")
                throw new InvalidDataException($"基础编辑器插入日期结果异常：{fallbackText}");
            // F06/R6：降级后调用 RetryWebEditor 必须实际递增初始化轮次并保留正文。
            var epochField = editor.GetType().GetField("_initEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var initFlagField = editor.GetType().GetField("_initializing", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var epochBefore = (int)epochField.GetValue(editor)!;
            if ((bool)initFlagField.GetValue(editor)!)
                throw new InvalidDataException("R6 复现失败：降级后 _initializing 仍为 true");
            Call(editor, "RetryWebEditor");
            var epochAfter = (int)epochField.GetValue(editor)!;
            if (epochAfter <= epochBefore)
                throw new InvalidDataException($"R6 复现失败：RetryWebEditor 未递增初始化轮次（{epochBefore} -> {epochAfter}）");
            if ((string)Call(editor, "get_CurrentMarkdown")! != "设备A 2026-12-24")
                throw new InvalidDataException("重试富文本后丢失基础编辑器正文");
            Console.WriteLine("基础编辑器降级、草稿保留、插入日期与重试轮次递增通过 (F06)");
        }
        finally { Call(composer, "Detach"); window.Close(); }
    }
}
