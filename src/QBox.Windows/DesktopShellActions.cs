using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using QBox.Windows.Shortcuts;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public static class DesktopShellActions
{
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");

    /// <summary>
    /// 查询当前 Windows 资源管理器是否启用了「隐藏已知文件类型的扩展名」。
    /// </summary>
    public static bool IsHideKnownFileExtensions()
    {
        try
        {
            SHGetSettings(out var state, 0x00000002 /* SSF_SHOWEXTENSIONS */);
            return (state.Flags & 0x00000002u) == 0;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or SEHException)
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("HideFileExt") is int value && value != 0;
        }
    }

    /// <summary>
    /// 用户在重名冲突提示中选择放弃建议名称（留在编辑框修改）时抛出，不作为通用取消直接关闭编辑器。
    /// </summary>
    public sealed class RenameConflictDeclinedException : OperationCanceledException
    {
        public RenameConflictDeclinedException() : base("已取消覆盖或重名改名。") { }
    }

    /// <summary>
    /// 允许测试替换扩展名修改确认回调，避免自动化测试被模态弹窗阻塞。
    /// </summary>
    public static Func<nint, bool>? ExtensionChangeConfirmer { get; set; }

    /// <summary>
    /// 允许测试替换重名冲突确认回调（参数：owner, 当前文件名, 目标名, 建议递增名），避免测试被模态弹窗阻塞。
    /// </summary>
    public static Func<nint, string, string, string, bool>? NameConflictConfirmer { get; set; }

    /// <summary>
    /// 允许测试拦截重命名错误提示弹窗。
    /// </summary>
    public static Action<nint, string>? RenameErrorNotifier { get; set; }

    /// <summary>
    /// 弹出 Windows 资源管理器同款的「更改扩展名」确认框。IFileOperation.RenameItem 不会自行询问，必须由调用方在提交前确认。
    /// </summary>
    public static bool ConfirmExtensionChange(nint owner = 0)
    {
        if (ExtensionChangeConfirmer is { } custom) return custom(owner);
        const uint yesNo = 0x04, warning = 0x30, taskModal = 0x2000, setForeground = 0x10000;
        const int yes = 6;
        return MessageBoxW(owner, "如果改变文件扩展名，可能会导致文件不可用。\n\n确实要更改吗？", "重命名",
            yesNo | warning | taskModal | setForeground) == yes;
    }

    /// <summary>
    /// 弹出 Windows 资源管理器同款的重名冲突询问框，询问是否自动追加序号重命名。
    /// </summary>
    public static bool ConfirmNameConflict(nint owner, string currentName, string requestedName, string suggestedName)
    {
        if (NameConflictConfirmer is { } custom) return custom(owner, currentName, requestedName, suggestedName);
        const uint yesNo = 0x04, question = 0x20, taskModal = 0x2000, setForeground = 0x10000;
        const int yes = 6;
        return MessageBoxW(owner,
            $"此目标已包含名为“{requestedName}”的项目。\n\n是否要将“{currentName}”重命名为“{suggestedName}”？",
            "确认文件重命名",
            yesNo | question | taskModal | setForeground) == yes;
    }

    /// <summary>
    /// 向桌面用户展示清晰的单次重命名错误原因，避免静默或吞进后台状态栏。
    /// </summary>
    public static void NotifyRenameError(nint owner, string message)
    {
        if (RenameErrorNotifier is { } custom) { custom(owner, message); return; }
        const uint ok = 0x00, warning = 0x30, taskModal = 0x2000, setForeground = 0x10000;
        MessageBoxW(owner, message, "重命名", ok | warning | taskModal | setForeground);
    }

    public static string Rename(string path, string name) => Rename(0, path, name);

    /// <summary>
    /// 通过 Windows Shell IFileOperation 执行重命名，前置处理语法/重名/扩展名确认，关闭 Shell 聚合错误窗口以保留清晰的错误反馈与撤销栈记录。
    /// </summary>
    public static string Rename(nint owner, string path, string name, bool confirmExtensionChange = true)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("请输入有效的文件名。");
        if (QBox.Core.Organization.DesktopRenamePolicy.ValidateFileNameSyntax(name) is { } syntaxError)
            throw new IOException(syntaxError);

        var directory = Path.GetDirectoryName(path)
            ?? throw new IOException("无法确定文件所在目录。");
        var destination = Path.Combine(directory, name);
        if (path.Equals(destination, StringComparison.Ordinal)) return path;

        var isDirectory = Directory.Exists(path);
        // 仅改大小写不视为重名冲突；真正与其它项目重名时按原生交互询问是否递增编号，绝不直接覆盖或抛 0x80070057。
        if (!path.Equals(destination, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(destination) || Directory.Exists(destination)))
        {
            var suggested = QBox.Core.Organization.DesktopRenamePolicy.BuildUniqueCollisionName(name,
                candidate => File.Exists(Path.Combine(directory, candidate)) || Directory.Exists(Path.Combine(directory, candidate)),
                isDirectory);
            if (!ConfirmNameConflict(owner, Path.GetFileName(path), name, suggested))
                throw new RenameConflictDeclinedException();
            name = suggested;
            destination = Path.Combine(directory, name);
        }

        // 仅对普通文件且扩展名实际变更（忽略大小写）时弹出原生确认；目录、隐藏扩展名或仅改大小写不弹。
        if (confirmExtensionChange && File.Exists(path) && !isDirectory &&
            !string.Equals(Path.GetExtension(path), Path.GetExtension(name), StringComparison.OrdinalIgnoreCase) &&
            !ConfirmExtensionChange(owner))
        {
            throw new OperationCanceledException();
        }

        string? actual = null;
        RenameGroup(owner, [(path, name)], (_, target) => actual = target);
        return actual ?? throw new IOException("系统未返回重命名结果。");
    }

    // 同一批只提交一次。即使后续项目被取消，也必须同步已经成功的文件。
    public static void RenameGroup(nint owner, IReadOnlyList<(string Path, string Name)> changes, Action<string, string> renamed)
    {
        if (changes.Count == 0) return;
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClass, true)!)!;
        var items = new List<IDesktopShellItem>();
        var results = new TransferProgress(changes.Select(item => item.Path));
        uint cookie = 0;
        try
        {
            if (owner != 0) Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
            Marshal.ThrowExceptionForHR(operation.Advise(results, out cookie));
            const uint addUndoRecord = 0x20000000, noErrorUi = 0x0400;
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(addUndoRecord | noErrorUi));
            var iid = typeof(IDesktopShellItem).GUID;
            foreach (var (path, name) in changes)
            {
                if (!Path.IsPathFullyQualified(path) || QBox.Core.Organization.DesktopRenamePolicy.ValidateFileNameSyntax(name) != null)
                    throw new IOException("文件路径或目标名称无效。");
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, in iid, out var item));
                items.Add(item);
                Marshal.ThrowExceptionForHR(operation.RenameItem(item, name, 0));
            }
            Marshal.ThrowExceptionForHR(operation.PerformOperations());
            Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
            if (results.Error < 0) Marshal.ThrowExceptionForHR(results.Error);
            if (aborted) throw new OperationCanceledException();
            if (results.Completed.Count != changes.Count) throw new IOException($"已重命名 {results.Completed.Count}/{changes.Count} 项，请检查文件状态。");
        }
        finally
        {
            if (cookie != 0) operation.Unadvise(cookie);
            foreach (var item in items) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
            foreach (var pair in results.Completed) renamed(pair.Key, pair.Value);
        }
    }

    public static string CreateDesktopItem(bool directory) =>
        CreateItem(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), directory);

    public static string CreateItem(string desktop, bool directory)
    {
        if (!Directory.Exists(desktop)) throw new IOException("Windows 桌面目录不可用。");
        var stem = directory ? "新建文件夹" : "新建文本文档";
        for (var index = 1; index <= 10000; index++)
        {
            var name = index == 1 ? stem : $"{stem} ({index})";
            var path = Path.Combine(desktop, directory ? name : name + ".txt");
            if (directory)
            {
                if (Directory.Exists(path) || File.Exists(path)) continue;
                var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClass, true)!)!;
                IDesktopShellItem? parent = null;
                var progress = new TransferProgress([]);
                uint cookie = 0;
                try
                {
                    var iid = typeof(IDesktopShellItem).GUID;
                    Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(desktop, 0, in iid, out parent));
                    Marshal.ThrowExceptionForHR(operation.Advise(progress, out cookie));
                    Marshal.ThrowExceptionForHR(operation.SetOperationFlags(0x20000000 | 0x0008));
                    Marshal.ThrowExceptionForHR(operation.NewItem(parent, 0x10, name, 0, 0));
                    Marshal.ThrowExceptionForHR(operation.PerformOperations());
                    if (progress.NewPath is { } actual) return actual;
                    if (progress.Error < 0) Marshal.ThrowExceptionForHR(progress.Error);
                    throw new OperationCanceledException();
                }
                finally
                {
                    if (cookie != 0) operation.Unadvise(cookie);
                    if (parent != null) Marshal.ReleaseComObject(parent);
                    Marshal.ReleaseComObject(operation);
                }
            }
            else
            {
                try { using var file = File.Open(path, FileMode.CreateNew); return path; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
        }
        throw new IOException("桌面中同名项目过多。");
    }

    public static string[] Recycle(nint owner, IEnumerable<string> paths) =>
        Operate(owner, paths, null, false, captureTransfers: true);

    public static string[] Paste(nint owner, IEnumerable<string> paths, bool cut, Action<string> completed) =>
        Operate(owner, paths, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), cut,
            captureTransfers: true, completed);

    /// <summary>
    /// 调用 Windows Shell 打开文件、目录、快捷方式或虚拟桌面项目的「属性」对话框。
    /// </summary>
    public static void ShowProperties(nint owner, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        var info = new ShellExecuteInfo
        {
            Size = Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x0000000C | 0x00000400, // SEE_MASK_INVOKEIDLIST | SEE_MASK_FLAG_NO_UI
            Window = owner,
            Verb = "properties",
            File = target.StartsWith("::{", StringComparison.Ordinal) ? "shell:" + target : target,
            Show = 1
        };
        if (!ShellExecuteExW(ref info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public static bool ContainsFolder(string source, string destination)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var child = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        return child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameVolume(IEnumerable<string> paths, string targetFolder)
    {
        var buffer = new StringBuilder(1024);
        string? VolumePath(string path) => GetVolumePathNameW(path, buffer, buffer.Capacity) ? buffer.ToString() : Path.GetPathRoot(path);
        var volume = VolumePath(targetFolder);
        return volume != null && paths.All(path => string.Equals(VolumePath(path), volume, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ReadFolderShortcut(string path)
    {
        var target = ReadShortcutTarget(path);
        return target != null && Directory.Exists(target) ? target : null;
    }

    public static string? ReadShortcutTarget(string path)
    {
        if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            // 只读快捷方式已保存的路径，不调用 Resolve 搜索或修复失效链接。
            var action = ShellLinkReader.ReadPath(path, allowNetworkTarget: true);
            return action?.Target;
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static string[] TransferToFolder(nint owner, IEnumerable<string> paths, string targetFolder, bool move)
    {
        var target = Path.GetFullPath(targetFolder);
        var source = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);
        var folders = source.Where(Directory.Exists).ToArray();
        if (folders.Length != 0)
        {
            // 目录联接和符号链接可以绕过字面路径前缀，执行前再按实际文件系统路径验证。
            var actualTarget = FinalPath(target);
            if (folders.Any(path => ContainsFolder(path, target) || ContainsFolder(FinalPath(path), actualTarget)))
                throw new IOException("不能将文件夹放入自身或其子文件夹。");
        }
        return Operate(owner, source, target, move, captureTransfers: true);
    }

    private static string FinalPath(string path)
    {
        using var handle = CreateFileW(path, 0, 7, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var buffer = new StringBuilder(512);
        var count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 2);
        if (count >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)count + 1));
            count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 2);
        }
        if (count == 0 || count >= buffer.Capacity)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // NT 卷路径可以识别同一目录的不同盘符；添加设备前缀后可沿用 Windows 路径归一化。
        return @"\\?\GLOBALROOT" + buffer;
    }

    private static string[] Operate(nint owner, IEnumerable<string> paths, string? destination, bool cut, bool captureTransfers = false, Action<string>? completed = null)
    {
        var targets = paths.Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length == 0) return [];
        if (destination is { Length: 0 }) throw new IOException("Windows 桌面目录不可用。");
        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        var comObjects = new List<object>();
        var results = captureTransfers ? new TransferProgress(targets) : null;
        uint cookie = 0;
        try
        {
            IDesktopShellItem Item(string path)
            {
                var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, in iid, out var item));
                comObjects.Add(item);
                return item;
            }

            Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
            if (results != null) Marshal.ThrowExceptionForHR(operation.Advise(results, out cookie));
            const uint recycleOnDelete = 0x00080000;
            const uint allowUndo = 0x0040;
            const uint renameOnCollision = 0x0008;
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(allowUndo | (destination == null ? recycleOnDelete : renameOnCollision)));
            var folder = destination == null ? null : Item(destination);
            foreach (var path in targets)
            {
                var item = Item(path);
                var result = folder == null ? operation.DeleteItem(item, 0) : cut
                    ? operation.MoveItem(item, folder, null, 0) : operation.CopyItem(item, folder, null, 0);
                Marshal.ThrowExceptionForHR(result);
            }
            Marshal.ThrowExceptionForHR(operation.PerformOperations());
            Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
            if (aborted && results?.Destinations.Count is null or 0) throw new OperationCanceledException();
            if (results is { Destinations.Count: 0, Error: < 0 }) Marshal.ThrowExceptionForHR(results.Error);
            return results?.Destinations.ToArray() ?? [];
        }
        finally
        {
            if (cookie != 0) operation.Unadvise(cookie);
            if (completed != null && results != null)
                foreach (var source in results.Completed.Keys) completed(source);
            foreach (var item in comObjects) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopShellItem
    {
        void BindToHandler();
        void GetParent();
        [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class TransferProgress(IEnumerable<string> sources) : ITransferProgress
    {
        private readonly HashSet<string> _sources = new(sources, StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string> Completed { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlyCollection<string> Destinations => Completed.Values;
        internal int Error { get; private set; }

        private int Record(IDesktopShellItem source, int error, IDesktopShellItem? created)
        {
            // 冲突时 Explorer 可能改名。只把已完成的顶层项目和真实目标路径交给布局。
            if (source.GetDisplayName(0x80058000, out var path) >= 0 && _sources.Remove(path))
            {
                if (error < 0) Error = error;
                else if (created != null && created.GetDisplayName(0x80058000, out var target) >= 0) Completed[path] = target;
            }
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IDesktopShellItem source, string? name) => 0;
        public int PostRenameItem(uint flags, IDesktopShellItem source, string? name, int result, IDesktopShellItem? created) =>
            Record(source, result, created);
        public int PreMoveItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, string? name) => 0;
        public int PostMoveItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, string? name, int result, IDesktopShellItem? created) =>
            Record(source, result, created);
        public int PreCopyItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, string? name) => 0;
        public int PostCopyItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, string? name, int result, IDesktopShellItem? created) =>
            Record(source, result, created);
        public int PreDeleteItem(uint flags, IDesktopShellItem source) => 0;
        public int PostDeleteItem(uint flags, IDesktopShellItem source, int result, IDesktopShellItem? created)
        {
            // 回收站移动可返回非零成功码。跳过同样可能是非负状态，需确认原路径确实消失。
            if (result >= 0 && source.GetDisplayName(0x80058000, out var path) >= 0 && _sources.Remove(path))
            {
                if (GetFileAttributesW(path) == uint.MaxValue && Marshal.GetLastWin32Error() is 2 or 3)
                    Completed[path] = path;
            }
            return 0;
        }
        public int PreNewItem(uint flags, IDesktopShellItem folder, string? name) => 0;
        internal string? NewPath { get; private set; }
        public int PostNewItem(uint flags, IDesktopShellItem folder, string? name, string? template, uint attributes, int result, IDesktopShellItem? created)
        {
            if (result < 0) Error = result;
            else if (created != null && created.GetDisplayName(0x80058000, out var actual) >= 0) NewPath = actual;
            return 0;
        }
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferProgress
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IDesktopShellItem source, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostRenameItem(uint flags, IDesktopShellItem source, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IDesktopShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IDesktopShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IDesktopShellItem source, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IDesktopShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IDesktopShellItem source);
        [PreserveSig] int PostDeleteItem(uint flags, IDesktopShellItem source, int result, IDesktopShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostNewItem(uint flags, IDesktopShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IDesktopShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        // 保留 SDK 的 vtable 顺序；未直接调用的项目只占槽位。
        [PreserveSig] int Advise(ITransferProgress sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        [PreserveSig] int SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        [PreserveSig] int RenameItem(IDesktopShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, nint sink);
        void RenameItems();
        [PreserveSig] int MoveItem(IDesktopShellItem item, IDesktopShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);
        void MoveItems();
        [PreserveSig] int CopyItem(IDesktopShellItem item, IDesktopShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);
        void CopyItems();
        [PreserveSig] int DeleteItem(IDesktopShellItem item, nint sink);
        void DeleteItems();
        [PreserveSig] int NewItem(IDesktopShellItem folder, uint attributes,
            [MarshalAs(UnmanagedType.LPWStr)] string name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public nint Window;
        public string? Verb;
        public string? File;
        public string? Parameters;
        public string? Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public string? Class;
        public nint KeyClass;
        public uint HotKey;
        public nint IconOrMonitor;
        public nint Process;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
    [StructLayout(LayoutKind.Sequential)]
    private struct ShellFlagState
    {
        public uint Flags;
    }

    [DllImport("shell32.dll")]
    private static extern void SHGetSettings(out ShellFlagState lpsfs, uint dwMask);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint binding, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDesktopShellItem item);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, int length);
}
