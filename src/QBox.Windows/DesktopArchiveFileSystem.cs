using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using QBox.Core.Organization;
using QBox.Windows.Ntfs;

namespace QBox.Windows;

public sealed record ArchiveTransfer(string? StagingPath, ArchiveIdentity Identity, bool Published);

[SupportedOSPlatform("windows")]
public sealed partial class DesktopArchiveFileSystem
{
    public static string CurrentDesktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public ArchiveSource Inspect(string path)
    {
        try
        {
            ValidateLocalPath(path, allowMissing: false);
            return new(path, InspectFile(path));
        }
        catch (Exception error) when (IsFileError(error))
        {
            return new(path, null, error.Message);
        }
    }

    public ArchiveIdentity Move(string source, ArchiveIdentity expected, string destination,
        Action<ArchiveTransfer> checkpoint, CancellationToken token)
    {
        ValidateLocalPath(source, allowMissing: false);
        ValidateLocalPath(destination, allowMissing: true);
        ValidateOrdinaryFile(source);
        token.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(destination)!;
        if (Exists(destination)) throw new IOException("目标已被占用，请重新预览");

        // 持有可删除的源句柄，复制期间阻止源文件被写入、替换或重命名。
        using var handle = Open(source, 0x80010000, 1);
        using var input = new FileStream(handle, FileAccess.Read);
        if (Fingerprint(handle, input.Length) != expected) throw new IOException("源文件已变化，请重新预览");
        var creationTime = ReadFileTimes(handle).Creation;
        Directory.CreateDirectory(parent);
        ValidateLocalPath(parent, allowMissing: false);
        var volume = NativeFileIdentity.Read(parent).VolumeSerial;
        if (NativeFileIdentity.Read(handle).VolumeSerial == volume)
        {
            checkpoint(new(null, expected, false));
            token.ThrowIfCancellationRequested();
            Rename(handle, destination);
            return expected;
        }

        var staging = Path.Combine(parent, $".qbox-archive-{Guid.NewGuid():N}.tmp");
        ArchiveIdentity? stagedIdentity = null;
        var published = false;
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stagedIdentity = Fingerprint(output.SafeFileHandle, 0);
                checkpoint(new(staging, stagedIdentity, false));
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                }
                output.Flush(flushToDisk: true);
                var sourceHash = hash.GetHashAndReset();
                output.Dispose();
                File.SetCreationTimeUtc(staging, creationTime);
                File.SetLastWriteTimeUtc(staging, new DateTime(expected.LastWriteUtc, DateTimeKind.Utc));
                using var target = Open(staging, 0x80010000, 1);
                using var verified = new FileStream(target, FileAccess.Read);
                if (verified.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(sourceHash, SHA256.HashData(verified)))
                    throw new IOException("跨盘副本校验失败，源文件已保留");
                var identity = Fingerprint(target, verified.Length);
                if (identity.Id != stagedIdentity.Id) throw new IOException("临时副本已被替换");
                checkpoint(new(staging, identity, false));
                token.ThrowIfCancellationRequested();
                Rename(target, destination);
                published = true;
                checkpoint(new(null, identity, true));
                token.ThrowIfCancellationRequested();
                MarkDelete(handle);
                return identity;
            }
        }
        finally
        {
            if (!published && stagedIdentity != null) DiscardStaging(staging, stagedIdentity.Id);
        }
    }

    public static void DiscardStaging(string path, string identity)
    {
        if (!Path.GetFileName(path).StartsWith(".qbox-archive-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".tmp", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            ValidateLocalPath(path, allowMissing: false);
            using var handle = Open(path, 0x10000, 1);
            if (NativeFileIdentity.Read(handle).ToString() == identity) MarkDelete(handle);
        }
        catch (Exception error) when (IsFileError(error)) { }
    }

    public static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or Win32Exception or ArgumentException or NotSupportedException;

    public static void ValidateLocalPath(string path, bool allowMissing)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("请选择本地固定磁盘上的目录");
        var root = Path.GetPathRoot(path)!;
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("当前仅支持可用的本地固定 NTFS 磁盘");
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("链接或仅在线项目已跳过");
            }
            catch (FileNotFoundException) when (allowMissing) { }
            catch (DirectoryNotFoundException) when (allowMissing) { }
        }
    }

    private static ArchiveIdentity InspectFile(string path)
    {
        ValidateOrdinaryFile(path);
        using var handle = Open(path, 0x80000000, 7);
        return Fingerprint(handle, RandomAccess.GetLength(handle));
    }

    private static ArchiveIdentity Fingerprint(SafeFileHandle handle, long length) =>
        new(NativeFileIdentity.Read(handle).ToString(), length, ReadFileTimes(handle).LastWrite.Ticks);

    private static (DateTime Creation, DateTime LastWrite) ReadFileTimes(SafeFileHandle handle)
    {
        if (!GetFileTime(handle, out var creation, out _, out var lastWrite))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法核对文件时间");
        return (DateTime.FromFileTimeUtc(creation), DateTime.FromFileTimeUtc(lastWrite));
    }

    private static void ValidateOrdinaryFile(string path, bool allowShortcut = false)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline |
            FileAttributes.System | FileAttributes.Hidden | FileAttributes.Encrypted | FileAttributes.ReadOnly |
            FileAttributes.SparseFile | FileAttributes.Compressed)) != 0 ||
            (!allowShortcut && Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) ||
            Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase))
            throw new IOException("目录、快捷方式或特殊文件已跳过");
        var stream = FindFirstStream(path, 0, out _, 0);
        if (stream == new nint(-1)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法核对文件的数据流");
        try
        {
            if (FindNextStream(stream, out _)) throw new IOException("带有附加数据流的文件已跳过");
            var error = Marshal.GetLastPInvokeError();
            if (error != 38) throw new Win32Exception(error, "无法核对文件的数据流");
        }
        finally { FindClose(stream); }
    }

    private static SafeFileHandle Open(string path, uint access, uint share, bool directory = false)
    {
        for (var retry = 0; ; retry++)
        {
            var handle = CreateFile(Extended(path), access, share, 0, 3, directory ? 0x02200000u : 0x00200000u, 0);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (retry >= 3 || error is not (32 or 33))
                throw new Win32Exception(error, "无法锁定文件，可能正在使用或没有权限");
            Thread.Sleep(25 * (retry + 1));
        }
    }

    private static string Extended(string path) => @"\\?\" + Path.GetFullPath(path);

    private static void Rename(SafeFileHandle handle, string destination)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(Extended(destination));
        var lengthOffset = IntPtr.Size * 2;
        var buffer = new byte[lengthOffset + sizeof(int) + name.Length];
        BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), name.Length);
        name.CopyTo(buffer.AsSpan(lengthOffset + sizeof(int)));
        if (!SetFileInformationByHandle(handle, 3, buffer, (uint)buffer.Length))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法移动文件，源文件已保留");
    }

    private static void MarkDelete(SafeFileHandle handle)
    {
        if (!SetFileInformationByHandle(handle, 4, [1], 1))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法移除源文件，两处均已保留");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileTime(SafeFileHandle handle, out long creation, out long lastAccess, out long lastWrite);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] info, uint length);
    [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstStream(string path, int level, out StreamData data, int flags);
    [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStream(nint stream, out StreamData data);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint stream);
}
