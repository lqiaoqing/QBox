using System.Windows;
using System.Windows.Input;
using System.IO;
using QBox.Core.Organization;
using QBox.Desktop.Organization;
using QBox.Windows;

internal static class DesktopCommandsProbe
{
    internal static DesktopItemCommands Commands() => new(_ => { }, (_, _) => { }, () => { },
        message => throw new InvalidOperationException(message), (_, _) => false);

    private sealed class TestClipboard : DesktopFileClipboard
    {
        private uint _version;
        private DataObject? _data;
        internal override uint Sequence => _version;
        internal override IDataObject? Read() => _data;
        internal override void Write(DataObject data) { _data = data; _version++; }
        internal override void WriteText(string text) => Write(new DataObject(DataFormats.UnicodeText, text));
        internal override void ClearIfCurrent(uint sequence)
        {
            if (sequence == _version) { _data = null; _version++; }
        }
    }

    private static void CheckKeys(DesktopIcon[] icons)
    {
        var window = new Window();
        var clipboard = new TestClipboard();
        var actions = new List<string>();
        var commands = new DesktopItemCommands(_ => { }, (_, _) => { }, () => { }, m => throw new InvalidDataException(m),
            (_, paths) => { actions.Add("place"); return true; })
        {
            FileClipboard = clipboard,
            History = (_, redo) => actions.Add(redo ? "redo" : "undo"),
            NewFolder = _ => actions.Add("new")
        };
        void Press(Key key, ModifierKeys mods = ModifierKeys.Control)
        {
            if (!commands.HandleKey(window, key, mods, icons, () => { }, window)) throw new InvalidOperationException(key.ToString());
        }
        Press(Key.N, ModifierKeys.Control | ModifierKeys.Shift);
        Press(Key.Z);
        Press(Key.Y);
        Press(Key.X);
        Check(icons.All(i => commands.IsCut(i.Target)), "剪切状态");
        Press(Key.V);
        Check(clipboard.Read() == null && actions.SequenceEqual(["new", "undo", "redo", "place"]), "快捷键与同桌面剪切粘贴");
        Press(Key.X);
        Press(Key.Escape, ModifierKeys.None);
        Check(clipboard.Read() == null && icons.All(i => !commands.IsCut(i.Target)), "Esc 取消剪切");
        Press(Key.X);
        var other = new DataObject(DataFormats.FileDrop, icons.Select(i => i.Target).ToArray());
        clipboard.Write(other);
        Press(Key.Escape, ModifierKeys.None);
        Check(ReferenceEquals(clipboard.Read(), other) && icons.All(i => !commands.IsCut(i.Target)), "同路径外部剪贴板保护");
        Press(Key.C, ModifierKeys.Control | ModifierKeys.Shift);
        Check(clipboard.Read()?.GetData(DataFormats.UnicodeText) is string text &&
            text == string.Join(Environment.NewLine, icons.Select(i => $"\"{i.Target}\"")), "复制为路径");
        var partial = new DesktopItemCommands(_ => { }, (_, _) => { }, () => { }, _ => { }, (_, _) => false)
        {
            FileClipboard = clipboard,
            PasteFiles = (_, paths, _, done) =>
            {
                done(paths.First());
                throw new OperationCanceledException();
            }
        };
        partial.PutClipboard(icons, true);
        partial.Paste(window);
        Check(!partial.IsCut(icons[0].Target) && partial.IsCut(icons[1].Target) &&
            clipboard.Read()?.GetData(DataFormats.FileDrop) is string[] left && left.SequenceEqual(icons.Skip(1).Select(i => i.Target)),
            "部分粘贴取消后仅保留未完成项目");
        window.Close();
    }

    internal static int Run()
    {
        var root = Directory.CreateTempSubdirectory("qbox-commands-");
        try
        {
            string PathOf(string name) => Path.Combine(root.FullName, name);
            var folder = DesktopShellActions.CreateItem(root.FullName, true);
            var second = DesktopShellActions.CreateItem(root.FullName, true);
            Check(Directory.Exists(folder) && Directory.Exists(second) && folder != second, "新建与重名递增");
            var icons = new[] { "a.txt", "b.txt", "c.md" }.Select(name =>
            {
                File.WriteAllText(PathOf(name), name);
                return new DesktopIcon(name, PathOf(name), false, false, new(0, 0, 100, 100, 48));
            }).ToArray();
            File.WriteAllText(PathOf("测试 (2).txt"), "保留");
            CheckKeys(icons);
            var changes = DesktopRenamePolicy.PlanBatch(icons, "测试.txt", false, p => File.Exists(p) || Directory.Exists(p));
            Check(changes.Select(x => x.Name).SequenceEqual(["测试 (1).txt", "测试 (3).txt", "测试 (1).md"]), "混合扩展名和冲突跳号");
            var results = new Dictionary<string, string>();
            DesktopShellActions.RenameGroup(0, changes, results.Add);
            Check(results.Count == 3 && changes.All(c => results[c.Path] == PathOf(c.Name) &&
                File.ReadAllText(results[c.Path]) == Path.GetFileName(c.Path) && !File.Exists(c.Path)) &&
                File.ReadAllText(PathOf("测试 (2).txt")) == "保留", "Shell 批量改名和内容保全");
            var sample = icons[0] with { Target = results[icons[0].Target], Name = changes[0].Name };
            var tip = DesktopFileContextMenu.ReadTip(sample);
            Console.WriteLine($"Shell 信息提示长度 {tip?.Length ?? 0}");
            var copied = DesktopShellActions.TransferToFolder(0, [sample.Target], folder, false);
            var moved = DesktopShellActions.TransferToFolder(0, copied, second, true);
            Check(File.Exists(sample.Target) && !File.Exists(copied.Single()) && File.ReadAllText(moved.Single()) == "a.txt", "隔离目录复制和移动");
            var fence = new DesktopFence(Guid.NewGuid(), "测试");
            var state = DesktopOrganizerState.Empty with { Fences = [fence],
                LooseLayout = [new(sample.Target, "primary", 1, 2, 100, 200)] };
            var history = new DesktopLayoutHistory();
            var next = state.Assign([sample.Target], fence.Id) with { Fences = [fence with { ManualOrder = [sample.Target] }] };
            history.Record(state, next);
            state = next;
            var calls = 0;
            DesktopHistoryResult Apply(bool redo) => history.Apply(redo, state, s => { state = s; return true; }, () => { calls++; return true; });
            Check(Apply(false) == DesktopHistoryResult.Layout && state.Assignments.Length == 0 && state.Fences[0].ManualOrder == null, "撤销归属");
            Check(Apply(true) == DesktopHistoryResult.Layout && state.Assignments.Single().BoxId == fence.Id &&
                state.Fences[0].ManualOrder!.Single() == sample.Target && File.Exists(sample.Target) && calls == 0, "重做不修改文件");
            history.FileOperation();
            Check(Apply(false) == DesktopHistoryResult.Shell && Apply(false) == DesktopHistoryResult.Layout &&
                Apply(true) == DesktopHistoryResult.Layout && Apply(true) == DesktopHistoryResult.Shell && calls == 2, "文件和布局历史分流");
            state = state with { Fences = [] };
            Check(Apply(false) == DesktopHistoryResult.Shell && calls == 3, "历史边界");
            Check(Apply(false) == DesktopHistoryResult.None && calls == 3, "失效布局不能改写状态");
            // 使用私有目录模拟 Shell 执行端，绝不触发用户的全局撤销栈。
            var before = PathOf("history-a.txt");
            var after = PathOf("history-b.txt");
            File.WriteAllText(before, "history");
            var isolated = new DesktopLayoutHistory();
            var keys = new DesktopItemCommands(_ => { }, (_, _) => { }, () => { },
                message => throw new InvalidDataException(message), (_, _) => false)
            {
                History = (_, redo) => Check(isolated.Apply(redo, state, _ => false, () =>
                {
                    var item = new DesktopShellMenuItem(redo ? "恢复 重命名(&R)\tCtrl+Y" : "撤消 重命名(&U)\tCtrl+Z");
                    if (DesktopBackgroundMenu.Classify(item) != (redo ? DesktopMenuSlot.Redo : DesktopMenuSlot.Undo)) return false;
                    File.Move(redo ? before : after, redo ? after : before);
                    return true;
                }) == DesktopHistoryResult.Shell, "历史命令分发")
            };
            var host = new Window();
            for (var round = 0; round < 30; round++)
            {
                File.Move(before, after);
                isolated.FileOperation();
                if (!keys.HandleKey(host, Key.Z, ModifierKeys.Control, [], () => { }, host) ||
                    !File.Exists(before) || File.Exists(after) ||
                    !keys.HandleKey(host, Key.Y, ModifierKeys.Control, [], () => { }, host) ||
                    !File.Exists(after) || File.Exists(before) || File.ReadAllText(after) != "history")
                    throw new InvalidDataException($"第 {round + 1} 轮历史文件校验失败");
                File.Move(after, before);
            }
            host.Close();
            Check(File.Exists(before), "隔离文件撤销与重做 30 轮（模拟 Shell 命令）");
            Check(DesktopOrganizer.WheelSize(48, 3) == 60 && DesktopOrganizer.WheelSize(60, -3) == 48 &&
                DesktopOrganizer.WheelSize(16, -1) == 16 && DesktopOrganizer.WheelSize(256, 1) == 256, "滚轮缩放和边界");
            Console.WriteLine("Desktop commands probe passed");
            return 0;
        }
        finally { root.Delete(true); }
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {name}");
    }
}
