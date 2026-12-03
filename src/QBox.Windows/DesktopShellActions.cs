using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public static class DesktopShellActions
{
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");

    public static string Rename(string path, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' ') || !Path.IsPathFullyQualified(path))
            throw new IOException("请输入有效的文件名。");
        var destination = Path.Combine(Path.GetDirectoryName(path)!, name);
        if (path.Equals(destination, StringComparison.Ordinal)) return path;
        if (!path.Equals(destination, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(destination) || Directory.Exists(destination))) throw new IOException("同名项目已存在。");
        if (!MoveFileExW(path, destination, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return destination;
    }

    public static void CreateDesktopItem(bool directory)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(desktop)) throw new IOException("Windows 桌面目录不可用。");
        var stem = directory ? "新建文件夹" : "新建文本文档";
        for (var index = 1; index <= 10000; index++)
        {
            var name = index == 1 ? stem : $"{stem} ({index})";
            var path = Path.Combine(desktop, directory ? name : name + ".txt");
            if (directory)
            {
                if (CreateDirectoryW(path, 0)) return;
                var code = Marshal.GetLastWin32Error();
                if (code != 183) throw new System.ComponentModel.Win32Exception(code);
            }
            else
            {
                try { using var file = File.Open(path, FileMode.CreateNew); return; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
        }
        throw new IOException("桌面中同名项目过多。");
    }

    public static void Recycle(nint owner, IEnumerable<string> paths) => Operate(owner, paths, null, false);

    public static void Paste(nint owner, IEnumerable<string> paths, bool cut) =>
        Operate(owner, paths, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), cut);

    private static void Operate(nint owner, IEnumerable<string> paths, string? destination, bool cut)
    {
        var targets = paths.Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length == 0) return;
        if (destination is { Length: 0 }) throw new IOException("Windows 桌面目录不可用。");
        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        var comObjects = new List<object>();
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
            // 仅明确的删除手势进入回收站，格子和画布拖放只修改布局。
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
            if (aborted) throw new OperationCanceledException();
        }
        finally
        {
            foreach (var item in comObjects) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        // 保留 SDK 的 vtable 顺序；未直接调用的项目只占槽位。
        void Advise();
        void Unadvise();
        [PreserveSig] int SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        [PreserveSig] int SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        [PreserveSig] int MoveItem(IDesktopShellItem item, IDesktopShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);
        void MoveItems();
        [PreserveSig] int CopyItem(IDesktopShellItem item, IDesktopShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);
        void CopyItems();
        [PreserveSig] int DeleteItem(IDesktopShellItem item, nint sink);
        void DeleteItems();
        void NewItem();
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint binding, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDesktopShellItem item);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool MoveFileExW(string existing, string destination, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);
}
