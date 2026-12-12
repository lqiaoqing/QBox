namespace QBox.Core.DialogJump;

/// <summary>
/// 系统文件对话框类型。
/// </summary>
public enum FileDialogKind
{
    Unknown,
    OpenFile,
    SaveFile,
    SelectFolder
}

/// <summary>
/// 快选目录条目的来源分组。
/// </summary>
public enum DialogJumpSource
{
    Explorer,
    Favorite,
    Recent,
    System
}

/// <summary>
/// 在「打开」对话框中选中具体文件后的默认执行动作。
/// </summary>
public enum DialogJumpFileAction
{
    /// <summary>
    /// 跳转到文件所在目录并填入文件名，等待用户确认。
    /// </summary>
    FillOnly,

    /// <summary>
    /// 跳转到目录、填入文件名并直接触发确认打开。
    /// </summary>
    FillAndConfirm
}

/// <summary>
/// 文件对话框在屏幕坐标系下的物理像素矩形。
/// </summary>
public readonly record struct DialogJumpRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsValid => Width > 80 && Height > 60;
}

/// <summary>
/// 识别到的活跃系统文件对话框快照。
/// </summary>
public sealed record DialogJumpTarget(
    nint Handle,
    FileDialogKind Kind,
    string Title,
    string ProcessName,
    bool IsElevated,
    DialogJumpRect Bounds)
{
    public string KindLabel => Kind switch
    {
        FileDialogKind.SaveFile => "保存",
        FileDialogKind.SelectFolder => "选择文件夹",
        _ => "打开"
    };
}

/// <summary>
/// 对话框快选列表中的单个目录条目。
/// </summary>
public sealed record DialogJumpEntry(
    string Path,
    string DisplayName,
    DialogJumpSource Source,
    bool IsFavorite,
    DateTimeOffset LastUsedAt);

/// <summary>
/// 单次跳转操作结果。
/// </summary>
public sealed record DialogJumpResult(
    bool Succeeded,
    bool UsedClipboardFallback,
    string? Message);

/// <summary>
/// 纯规则辅助：统一解析对话框模式、动作配置及路径标准化逻辑，便于脱离 Win32 句柄做自动化校验。
/// </summary>
public static class DialogJumpRules
{
    public const string ActionFill = "fill";
    public const string ActionOpen = "open";

    public static DialogJumpFileAction ParseFileAction(string? setting) =>
        string.Equals(setting, ActionOpen, StringComparison.OrdinalIgnoreCase)
            ? DialogJumpFileAction.FillAndConfirm
            : DialogJumpFileAction.FillOnly;

    public static string NormalizeFileActionSetting(string? setting) =>
        ParseFileAction(setting) == DialogJumpFileAction.FillAndConfirm ? ActionOpen : ActionFill;

    /// <summary>
    /// 根据对话框标题、主确认按钮文案与控件特征推断「打开 / 保存 / 选择文件夹」类型。
    /// </summary>
    public static FileDialogKind ClassifyDialogKind(
        string? title,
        string? confirmButtonText,
        bool isFolderTreeDialog)
    {
        if (isFolderTreeDialog) return FileDialogKind.SelectFolder;

        var cleanTitle = (title ?? "").Trim();
        var cleanButton = (confirmButtonText ?? "").Replace("&", "", StringComparison.Ordinal).Trim();

        if (ContainsAny(cleanButton, "选择文件夹", "选取文件夹", "Select Folder", "Choose Folder") ||
            ContainsAny(cleanTitle, "选择文件夹", "选取文件夹", "浏览文件夹", "Select Folder", "Browse For Folder", "Choose Folder"))
        {
            return FileDialogKind.SelectFolder;
        }

        if (ContainsAny(cleanButton, "保存", "导出", "Save", "Export") ||
            ContainsAny(cleanTitle, "另存为", "保存", "导出", "Save As", "Save", "Export"))
        {
            return FileDialogKind.SaveFile;
        }

        return FileDialogKind.OpenFile;
    }

    /// <summary>
    /// 标准化本地目录路径，去除末尾多余分隔符（盘符根目录如 C:\ 除外）。
    /// </summary>
    public static string NormalizeDirectoryPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        var trimmed = rawPath.Trim().Trim('"');
        if (trimmed.Length == 0) return "";
        try
        {
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    /// <summary>
    /// 提取用于界面的简短目录名，盘符根目录保留完整根路径。
    /// </summary>
    public static string GetDisplayName(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath)) return "";
        var name = Path.GetFileName(normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? normalizedPath : name;
    }

    /// <summary>
    /// 判断「另存为」编辑框中当前内容是否属于可安全恢复的纯文件名（而非目录路径）。
    /// </summary>
    public static bool IsPreservableFileName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('/') || trimmed.Contains(':'))
            return false;
        return trimmed.Length <= 255;
    }

    /// <summary>
    /// 计算用于框选主文件名的前缀长度（不含扩展名）。
    /// </summary>
    public static int GetFileNameStemLength(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return 0;
        var dot = fileName.LastIndexOf('.');
        return dot > 0 ? dot : fileName.Length;
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
