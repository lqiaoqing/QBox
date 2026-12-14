using QBox.Core.Notes;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace QBox.EditorLab;

public partial class MainWindow : Window
{
    private static readonly string[] Engines = ["qbox", "vditor", "milkdown", "tiptap"];
    private static readonly string[] Samples =
    [
        "#开发 #问题\n\n**项目记录** 与 <u>下划线</u>\n\n==默认黄== ==[green]通过== ==[blue]备注== ==[pink]关注== ==[purple]待查==\n\n- [ ] 核对清单\n- [x] 已完成\n\n![](assets/demo.svg)\n\n最后一行",
        "第一段\n\n第二段",
        "图片之前\n\n![](assets/demo.svg)",
        "1. 一级\n   - 子项甲\n   - 子项乙\n2. 第二项\n\n> 引用\n\n```c\nint main() { return 0; }\n```\n\n尾行",
        Lines(80), Lines(1000)
    ];
    private static string Lines(int n) => string.Join("\n", Enumerable.Range(1,n).Select(i => $"line{i} 中文速记 ABCDEFGHIJKLMNOPQRSTUVWXYZ"));
    private readonly WebView2 _web = new();
    private readonly string? _report;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory,"www");
    private int _blocked;

    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        return app.Run(new MainWindow(args.Length == 2 && args[0] == "--report" ? args[1] : null));
    }

    private MainWindow(string? report)
    {
        InitializeComponent();
        _report = report;
        Engine.ItemsSource = new[] {"QBox 1.3.29", "Vditor", "Milkdown", "Tiptap"};
        Sample.ItemsSource = new[] {"标签与五色高亮","换行与列表","图片结尾","嵌套列表与代码","80 行正文","1000 行正文"};
        Engine.SelectedIndex = Sample.SelectedIndex = 0;
        Host.Child = _web;
        Controls.IsEnabled = false;
        Loaded += async (_,_) => await Start();
        Closed += (_,_) => _web.Dispose();
    }

    private async Task Start()
    {
        try
        {
            var profile = Path.Combine(Path.GetTempPath(),"QBox.EditorLab", Guid.NewGuid().ToString("N"));
            var env = await CoreWebView2Environment.CreateAsync(null,profile);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.NewWindowRequested += (_,e) => e.Handled = true;
            core.DownloadStarting += (_,e) => e.Cancel = true;
            core.PermissionRequested += (_,e) => e.State = CoreWebView2PermissionState.Deny;
            core.SetVirtualHostNameToFolderMapping("editor.example",_root,CoreWebView2HostResourceAccessKind.Deny);
            core.SetVirtualHostNameToFolderMapping("qbox-assets.local",Path.Combine(_root,"assets"),CoreWebView2HostResourceAccessKind.Allow);
            // 四组均只访问本地映射，避免粘贴的链接或第三方组件发出外部请求。
            core.NavigationStarting += (_,e) => e.Cancel = !Engines.Any(n => e.Uri == $"https://editor.example/{n}.html");
            core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_,e) =>
            {
                var uri = new Uri(e.Request.Uri);
                if (uri.Scheme is "data" or "blob" || uri.GetLeftPart(UriPartial.Authority) is "https://editor.example" or "https://qbox-assets.local") return;
                _blocked++;
                e.Response = env.CreateWebResourceResponse(null,403,"Offline","");
            };
            if (_report != null)
            {
                await RunTests(env);
                Close();
                return;
            }
            Engine.SelectionChanged += async (_,_) => await Refresh(true);
            Sample.SelectionChanged += async (_,_) => await Refresh(false);
            await Refresh(true);
        }
        catch(Exception ex)
        {
            Status.Text = ex.Message;
            if (_report != null) { File.WriteAllText(_report,ex.ToString()); Application.Current.Shutdown(1); }
        }
    }

    private async Task Refresh(bool navigate)
    {
        Controls.IsEnabled = false;
        Status.Text = "正在准备样例…";
        try
        {
            var text = Samples[Sample.SelectedIndex];
            Original.Text = text;
            Result.Clear();
            if (navigate) await Navigate(Engines[Engine.SelectedIndex]);
            await Set(text);
            Status.Text = "可直接输入、回车或使用 Ctrl+Z。切换样例或编辑器将丢弃本次试写。";
        }
        catch(Exception ex) { Status.Text = ex.Message; }
        finally { Controls.IsEnabled = true; }
    }

    private async void ResetClick(object sender, RoutedEventArgs args) => await Refresh(true);
    private async void ExportClick(object sender, RoutedEventArgs args)
    {
        try
        {
            Result.Text = await Get();
            Status.Text = Result.Text.TrimEnd() == Original.Text.TrimEnd() ? "与原文相同（忽略末尾空白）" : "内容有变化，请对照原文检查。仅显示导出内容，不写入文件。";
        }
        catch(Exception ex) { Status.Text = ex.Message; }
    }
    private async void ListClick(object sender, RoutedEventArgs args)
    {
        try { await Js("lab.list(); return true"); }
        catch(Exception ex) { Status.Text = ex.Message; }
    }

    private async Task<JsonElement> Js(string body)
    {
        var raw = await _web.ExecuteScriptAsync("(()=>{try{"+body+"}catch(e){return {error:String(e)}}})()").WaitAsync(TimeSpan.FromSeconds(20));
        var value = JsonSerializer.Deserialize<JsonElement>(raw);
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("error",out var error))
            throw new InvalidOperationException(error.GetString());
        return value;
    }

    private async Task Navigate(string name)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args) => done.TrySetResult(args.IsSuccess);
        _web.NavigationCompleted += Completed;
        try
        {
            _web.CoreWebView2.Navigate($"https://editor.example/{name}.html");
            if (!await done.Task.WaitAsync(TimeSpan.FromSeconds(10))) throw new IOException("页面加载失败");
        }
        finally { _web.NavigationCompleted -= Completed; }
        for (int i=0;i<250;i++)
        {
            var ready = await Js("return window.lab?'ready':window.failure||''");
            if (ready.GetString()=="ready") return;
            if (!string.IsNullOrEmpty(ready.GetString())) throw new InvalidOperationException(ready.GetString());
            await Task.Delay(20);
        }
        throw new TimeoutException("编辑器初始化超时");
    }

    private async Task Set(string text)
    {
        _web.Focus();
        await Js("lab.set("+JsonSerializer.Serialize(text)+");lab.end();return true");
    }
    private async Task<string> Get() => (await Js("return lab.get()")).GetString() ?? "";
    private Task Input(string text) => _web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new {text}));
    private Task Key(string key, int code, int modifiers) => _web.CoreWebView2.CallDevToolsProtocolMethodAsync(
        "Input.dispatchKeyEvent", JsonSerializer.Serialize(new {type="keyDown",key,code=key=="z"?"KeyZ":key,windowsVirtualKeyCode=code,modifiers,text=key=="Enter"?"\r":""}));

    // 用主程序的解析器检查重新打开后的语义，不把换行或空格差异直接判为丢失。
    private static object Inspect(string markdown)
    {
        var blocks = NoteMarkdownParser.ParseBlocks(markdown);
        return new
        {
            tags = NoteMarkdownParser.ExtractTags(markdown),
            colors = markdown.Split('\n').SelectMany(line => NoteMarkdownParser.ParseInlines(line))
                .Where(i => i.HighlightColor != null).Select(i => i.HighlightColor).Distinct().ToArray(),
            images = blocks.Count(b => b.Kind == NoteBlockKind.Image),
            numbers = blocks.Where(b => b.OrderNumber > 0).Select(b => b.OrderNumber).ToArray()
        };
    }

    private async Task RunTests(CoreWebView2Environment env)
    {
        var results = new List<object>();
        var only = Environment.GetEnvironmentVariable("QBOX_LAB_ENGINE");
        if (!string.IsNullOrEmpty(only) && !Engines.Contains(only)) throw new ArgumentException("未知编辑器");
        foreach (var name in Engines.Where(n => string.IsNullOrEmpty(only) || n == only))
        {
            _blocked = 0;
            try
            {
                var clock = Stopwatch.StartNew();
                await Navigate(name);
                var loadMs = clock.ElapsedMilliseconds;
                var cases = new List<object>();
                foreach (var text in Samples.Take(4))
                {
                    await Set(text);
                    await Task.Delay(170);
                    var before = await Get();
                    var preview = await Js("return [...document.querySelectorAll('img')].map(i=>i.naturalWidth)");
                    await Input("追加");
                    await Task.Delay(100);
                    var after = await Get();
                    await Task.Delay(600);
                    await Key("z",90,2);
                    await Task.Delay(100);
                    cases.Add(new {text,before,after,preview,readBack=Inspect(after),undo=await Get()});
                }
                await Set("输入法");
                await Task.Delay(120);
                await _web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.imeSetComposition",
                    JsonSerializer.Serialize(new { text = "zhongwen", selectionStart = 8, selectionEnd = 8 }));
                await Input("中文");
                await Task.Delay(150);
                var ime = await Get();
                await Set("#开发 ==[green]通过== 测试");
                await Task.Delay(120);
                await Input("追加");
                await Task.Delay(120);
                var sameLine = await Get();
                var rendering = await Js("return {marks:document.querySelectorAll('mark').length,literal:document.body.innerText.includes('[green]'),tag:document.querySelectorAll('.note-tag').length}");
                var lists = new List<string>();
                foreach (var shift in new[]{0,8})
                {
                    await Set("ABC");
                    await Task.Delay(120);
                    await Key("Enter",13,shift);
                    await Task.Delay(100);
                    await Js("lab.list();return true");
                    await Task.Delay(100);
                    await Input("XYZ");
                    await Task.Delay(100);
                    lists.Add(await Get());
                }
                // 同一 WebView 中比较热加载和实际键入后的 Markdown 导出，每组保留原始采样。
                var timing = new List<object>();
                foreach (var n in new[]{80,1000})
                {
                    var times = new List<double>();
                    var inputOnly = new List<double>();
                    var typing = new List<double>();
                    var timeouts = 0;
                    var ends = new List<bool>();
                    for(int i=0;i<5;i++)
                    {
                        var text = Lines(n)+"末尾"+i;
                        clock.Restart();
                        await Set(text);
                        int poll = 0;
                        for(;poll<100;poll++)
                        {
                            if ((await Js($"return document.hasFocus() && !!getSelection().anchorNode?.textContent?.includes('末尾{i}')")).GetBoolean()) break;
                            await Task.Delay(5);
                        }
                        if (poll == 100) timeouts++;
                        times.Add(clock.Elapsed.TotalMilliseconds);
                        await Task.Delay(70);
                        for(int j=0;j<4;j++)
                        {
                            clock.Restart();
                            await Input("测");
                            inputOnly.Add(clock.Elapsed.TotalMilliseconds);
                            var md = await Get();
                            typing.Add(clock.Elapsed.TotalMilliseconds);
                            ends.Add(md.TrimEnd().EndsWith("末尾"+i+new string('测',j+1),StringComparison.Ordinal));
                        }
                    }
                    timing.Add(new {n,times,timeouts,inputOnly,typing,correct=ends.Count(x=>x),total=ends.Count});
                }
                long memory = 0;
                foreach(var info in env.GetProcessInfos())
                {
                    try { using var process = Process.GetProcessById(info.ProcessId); memory += process.PrivateMemorySize64; }
                    catch (ArgumentException) { }
                }
                results.Add(new {name,loadMs,cases,ime,sameLine,sameLineReadBack=Inspect(sameLine),rendering,lists,timing,privateMiB=memory/1048576,blocked=_blocked});
            }
            catch(Exception e) { results.Add(new {name,error=e.ToString()}); }
        }
        File.WriteAllText(_report!,JsonSerializer.Serialize(new {webview=env.BrowserVersionString,results},new JsonSerializerOptions { WriteIndented=true }));
    }
}
