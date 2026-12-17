namespace QBox.Core.Organization;

/// <summary>
/// 对齐 Windows 原生桌面的重命名显示名、默认选区与目标文件名解析规则。
/// </summary>
public static class DesktopRenamePolicy
{
    /// <summary>
    /// 判断指定图标在进入重命名编辑框时是否隐藏真实扩展名（快捷方式始终隐藏，普通文件遵循系统设置）。
    /// </summary>
    public static bool IsExtensionHiddenInEditor(DesktopIcon icon, bool hideKnownExtensions)
    {
        if (icon.IsDirectory) return false;
        if (icon.IsShortcut) return true;
        if (!hideKnownExtensions || icon.Extension.Length == 0) return false;
        return !icon.Name.EndsWith(icon.Extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 获取进入重命名编辑框时应预填充的文本（不破坏原有扩展名边界）。
    /// </summary>
    public static string GetEditableName(DesktopIcon icon, bool hideKnownExtensions)
    {
        var fileName = Path.GetFileName(icon.Target);
        if (icon.IsDirectory) return fileName;
        if (icon.IsShortcut)
        {
            if (!string.IsNullOrEmpty(icon.Name) &&
                !icon.Name.EndsWith(icon.Extension, StringComparison.OrdinalIgnoreCase))
                return icon.Name;
            return fileName.Length > icon.Extension.Length
                ? fileName[..^icon.Extension.Length]
                : fileName;
        }
        if (IsExtensionHiddenInEditor(icon, hideKnownExtensions) &&
            fileName.Length > icon.Extension.Length)
            return fileName[..^icon.Extension.Length];
        return fileName;
    }

    /// <summary>
    /// 计算重命名编辑框初始默认选区长度：目录、无扩展名、已隐藏扩展名及纯点开头文件（如 .gitignore）全选，其余选中主文件名。
    /// </summary>
    public static int GetInitialSelectionLength(string editableName, bool isDirectory, bool isExtensionHidden)
    {
        if (string.IsNullOrEmpty(editableName)) return 0;
        if (isDirectory || isExtensionHidden) return editableName.Length;
        var dot = editableName.LastIndexOf('.');
        return dot > 0 ? dot : editableName.Length;
    }

    /// <summary>
    /// 判断提交的目标文件名是否实际改变了文件扩展名（仅大小写不同不算）。
    /// 目录没有扩展名语义；隐藏扩展名时会自动补回原扩展名，因此不会触发。
    /// </summary>
    public static bool ChangesExtension(DesktopIcon icon, string resolvedFileName)
    {
        if (icon.IsDirectory || string.IsNullOrEmpty(resolvedFileName)) return false;
        return !string.Equals(icon.Extension, Path.GetExtension(resolvedFileName), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// 在送入 Shell 前校验文件名基础语法与 Windows 保留名称，避免触发 Shell 通用错误框或进程级错误队列累积。
    /// </summary>
    public static string? ValidateFileNameSyntax(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "请输入有效的文件名。";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "文件名不能包含下列任何字符：\n\\ / : * ? \" < > |";
        if (name.EndsWith('.') || name.EndsWith(' '))
            return "文件名不能以空格或句点结尾。";
        var dot = name.IndexOf('.');
        var devicePart = (dot > 0 ? name[..dot] : name).TrimEnd();
        if (ReservedDeviceNames.Contains(devicePart))
            return "指定的文件名无效或属于系统保留名称。";
        return null;
    }

    /// <summary>
    /// 重名冲突时生成与 Windows 资源管理器一致的递增建议文件名，例如 "file (2).txt"。
    /// </summary>
    public static string BuildUniqueCollisionName(string targetFileName, Func<string, bool> exists, bool isDirectory = false)
    {
        var ext = isDirectory ? "" : Path.GetExtension(targetFileName);
        var stem = isDirectory || ext.Length == 0 ? targetFileName : targetFileName[..^ext.Length];
        for (var index = 2; index <= 10000; index++)
        {
            var candidate = $"{stem} ({index}){ext}";
            if (!exists(candidate)) return candidate;
        }
        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }

    /// <summary>
    /// 将用户在编辑框中输入的文本还原为文件系统目标文件名，绝不静默 Trim()。
    /// </summary>
    public static string ResolveTargetFileName(DesktopIcon icon, string userInput, bool hideKnownExtensions)
    {
        if (string.IsNullOrEmpty(userInput)) return userInput;
        if (IsExtensionHiddenInEditor(icon, hideKnownExtensions))
        {
            if (userInput.EndsWith(icon.Extension, StringComparison.OrdinalIgnoreCase))
                return userInput;
            return userInput + icon.Extension;
        }
        return userInput;
    }

    // 首项决定主文件名，各项保留自己的后缀。先规划整批名称，再让 Shell 提交，避免中途发现非法名称。
    public static IReadOnlyList<(string Path, string Name)> PlanBatch(IReadOnlyList<DesktopIcon> selection,
        string input, bool hideExtensions, Func<string, bool> exists)
    {
        var changes = new List<(string Path, string Name)>();
        if (selection.Count == 0) return changes;
        var first = selection[0];
        var stem = input;
        if (!first.IsDirectory && !IsExtensionHiddenInEditor(first, hideExtensions) &&
            first.Extension.Length > 0 && input.EndsWith(first.Extension, StringComparison.OrdinalIgnoreCase))
            stem = input[..^first.Extension.Length];
        if (ValidateFileNameSyntax(stem) is { } error) throw new IOException(error);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selection)
        {
            if (item.IsShellItem || Path.GetDirectoryName(item.Target) is not { } directory)
                throw new IOException("所选项目包含不支持批量重命名的对象。");
            var ext = item.IsDirectory || Path.GetFileName(item.Target) == item.Extension ? "" : item.Extension;
            var key = Path.Combine(directory, stem + ext);
            var n = counters.GetValueOrDefault(key, 1);
            while (true)
            {
                var name = $"{stem} ({n++}){ext}";
                if (name.Length > 255 || n > 100001) throw new IOException("文件名过长或同名项目过多。");
                var dest = Path.Combine(directory, name);
                if (reserved.Contains(dest) || (!dest.Equals(item.Target, StringComparison.OrdinalIgnoreCase) && exists(dest))) continue;
                reserved.Add(dest);
                counters[key] = n;
                if (dest != item.Target) changes.Add((item.Target, name));
                break;
            }
        }
        return changes;
    }
}
