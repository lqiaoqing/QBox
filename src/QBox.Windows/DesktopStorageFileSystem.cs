using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using QBox.Core.Organization;
using QBox.Windows.Applications;
using QBox.Windows.Ntfs;
using QBox.Windows.Shortcuts;

namespace QBox.Windows;

public sealed partial class DesktopArchiveFileSystem
{
    internal static (ulong Volume, string Id) DirectoryIdentity(string path)
    {
        using var handle = Open(path, 0x80, 7, directory: true);
        var id = NativeFileIdentity.Read(handle);
        return (id.VolumeSerial, id.ToString());
    }

    internal ArchiveSource InspectStorage(string path, CancellationToken token, ArchiveItemKind? knownKind = null,
        bool restoring = false)
    {
        var kind = knownKind ?? (Directory.Exists(path) ? ArchiveItemKind.Directory :
            Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? ArchiveItemKind.Shortcut : ArchiveItemKind.File);
        try
        {
            ValidateLocalPath(path, allowMissing: false);
            if (kind == ArchiveItemKind.Directory)
            {
                ValidateDirectoryContents(path, token);
                using var directory = Open(path, 0x80, 7, directory: true);
                return new(path, DirectoryFingerprint(directory), Kind: kind);
            }
            ValidateOrdinaryFile(path, allowShortcut: kind == ArchiveItemKind.Shortcut);
            if (kind == ArchiveItemKind.Shortcut && !restoring)
                ValidateShortcut(path);
            using var file = Open(path, 0x80000000, 7);
            return new(path, Fingerprint(file, RandomAccess.GetLength(file)), Kind: kind);
        }
        catch (Exception error) when (IsFileError(error) || error is COMException)
        {
            return new(path, null, error.Message, kind);
        }
    }

    internal ArchiveIdentity MoveStorage(string source, ArchiveItemKind kind, ArchiveIdentity expected, string destination,
        Action<ArchiveTransfer> checkpoint, bool restore, ulong volume, CancellationToken token)
    {
        ValidateLocalPath(source, allowMissing: false);
        ValidateLocalPath(destination, allowMissing: true);
        var directory = kind == ArchiveItemKind.Directory;
        if (!directory)
        {
            ValidateOrdinaryFile(source, allowShortcut: kind == ArchiveItemKind.Shortcut);
            if (kind == ArchiveItemKind.Shortcut && !restore) ValidateShortcut(source);
        }
        using var handle = Open(source, directory ? 0x10080u : 0x80010000u, 1, directory);
        if (NativeFileIdentity.Read(handle).VolumeSerial != volume)
            throw new IOException("桌面收纳只支持同盘移动");
        var identity = directory ? DirectoryFingerprint(handle) : Fingerprint(handle, RandomAccess.GetLength(handle));
        if (identity != expected) throw new IOException("项目已变化，请重新预览");
        if (directory) ValidateDirectoryContents(source, token);
        if (Exists(destination)) throw new IOException("目标已被占用，请重新预览");
        var parent = Path.GetDirectoryName(destination)!;
        if (!restore) Directory.CreateDirectory(parent);
        ValidateLocalPath(parent, allowMissing: false);
        using var targetParent = Open(parent, 0x80, 3, directory: true);
        if (NativeFileIdentity.Read(targetParent).VolumeSerial != volume)
            throw new IOException("桌面收纳只支持同盘移动");
        checkpoint(new(null, identity, false));
        token.ThrowIfCancellationRequested();
        Rename(handle, destination);
        return identity;
    }

    private static ArchiveIdentity DirectoryFingerprint(SafeFileHandle handle) =>
        new(NativeFileIdentity.Read(handle).ToString(), -1, 0);

    private static void ValidateDirectoryContents(string path, CancellationToken token)
    {
        var directories = new Stack<string>();
        directories.Push(path);
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(directory);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != FileAttributes.Directory)
                throw new IOException("目录含链接或仅在线项目");
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                attributes = File.GetAttributes(item);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    throw new IOException("目录含链接或仅在线项目");
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(item);
            }
        }
    }

    private static void ValidateShortcut(string path)
    {
        // 只读取保存的目标和工作目录，避免智能搜索或改写快捷方式。
        var shortcut = ShellApartment.Run(() => ShellLinkReader.ReadPath(path, requireAbsolute: true));
        if (shortcut == null || (shortcut.Flags & 0x1000) != 0 ||
            (shortcut.WorkingDirectory.Length != 0 &&
             (!Path.IsPathFullyQualified(shortcut.WorkingDirectory) || !Directory.Exists(shortcut.WorkingDirectory))))
            throw new IOException("快捷方式失效、依赖相对路径或需要 Windows Installer，已跳过");
        ValidateLocalPath(shortcut.Target, allowMissing: false);
        if (shortcut.WorkingDirectory.Length != 0) ValidateLocalPath(shortcut.WorkingDirectory, allowMissing: false);
    }
}
