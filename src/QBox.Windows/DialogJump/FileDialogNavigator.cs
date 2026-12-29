using System.Runtime.InteropServices;
using QBox.Core.DialogJump;

namespace QBox.Windows.DialogJump;

/// <summary>
/// 向标准 Windows「打开 / 保存 / 选择文件夹」对话框执行路径跳转、文件定位及「另存为」文件名保护。
/// </summary>
public static class FileDialogNavigator
{
    private const uint WmCommand = 0x0111;
    private const uint WmNextDlgCtl = 0x0028;
    private const uint WmSetText = 0x000C;
    private const uint WmGetText = 0x000D;
    private const uint WmGetTextLength = 0x000E;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint EmSetSel = 0x00B1;
    private const nint VkReturn = 0x0D;
    private const int IdOk = 1;

    /// <summary>
    /// 跳转到指定目录或文件。若对话框处于 UIPI 高权限隔离态，则返回剪贴板降级标记。
    /// </summary>
    public static async Task<DialogJumpResult> NavigateAsync(
        DialogJumpTarget target,
        string targetPath,
        DialogJumpFileAction fileAction)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return new DialogJumpResult(false, false, "目标路径无效");

        var isDir = Directory.Exists(targetPath);
        var isFile = !isDir && File.Exists(targetPath);
        if (!isDir && !isFile)
            return new DialogJumpResult(false, false, "目标路径已不存在");

        var directoryPath = isDir
            ? DialogJumpRules.NormalizeDirectoryPath(targetPath)
            : DialogJumpRules.NormalizeDirectoryPath(Path.GetDirectoryName(targetPath));
        if (directoryPath.Length == 0)
            return new DialogJumpResult(false, false, "无法解析目标目录");

        var fileName = isFile ? Path.GetFileName(targetPath) : "";

        if (!IsWindow(target.Handle))
            return new DialogJumpResult(false, false, "文件对话框已关闭");

        if (target.IsElevated)
            return new DialogJumpResult(false, true, "目标为管理员权限窗口，已复制路径，请按 Ctrl+V 粘贴");

        var controls = LocateControls(target.Handle);
        if (controls.FileNameEdit == 0 && controls.AddressToolbar == 0)
            return new DialogJumpResult(false, true, "未检测到兼容的路径输入框，已复制路径，请按 Ctrl+V 粘贴");

        // 「另存为」跳转到文件夹时，提前暂存用户已输入的文件名，导航完成后原样恢复。
        string? preservedFileName = null;
        if (isDir && target.Kind == FileDialogKind.SaveFile && controls.FileNameEdit != 0)
        {
            var existing = ReadControlText(controls.FileNameEdit);
            if (DialogJumpRules.IsPreservableFileName(existing))
                preservedFileName = existing.Trim();
        }

        BringDialogToForeground(target.Handle);

        // 若对话框当前已处于目标目录，直接跳过重复目录导航，避免在文件名框残留路径文本。
        var alreadyInTargetDir = controls.AddressToolbar != 0 && BreadcrumbMatchesDirectory(controls.AddressToolbar, directoryPath);
        var navigated = alreadyInTargetDir;
        if (!navigated)
        {
            // 实机验证：尾斜杠 + IDOK 主通道在打开、另存为与选择文件夹三种现代对话框下均可稳定切入目录且不误关对话框；
            // 若被特殊宿主拦截，再走带结果校验的地址栏兜底通道。
            navigated = controls.FileNameEdit != 0 &&
                        await TryNavigateViaFileNameEditAsync(target.Handle, controls.FileNameEdit, controls.OkButton, controls.AddressToolbar, directoryPath).ConfigureAwait(false);
            if (!navigated && controls.AddressToolbar != 0)
                navigated = await TryNavigateViaAddressBarAsync(target.Handle, controls.AddressToolbar, directoryPath).ConfigureAwait(false);
        }

        if (!navigated)
            return new DialogJumpResult(false, true, "该对话框未响应自动跳转，已复制路径，请按 Ctrl+V 粘贴");

        var displayDir = DialogJumpRules.GetDisplayName(directoryPath);

        if (isFile && controls.FileNameEdit != 0 && IsWindow(controls.FileNameEdit))
        {
            await ApplyFileNameWithSettleAsync(target.Handle, controls.FileNameEdit, fileName).ConfigureAwait(false);

            if (fileAction == DialogJumpFileAction.FillAndConfirm && target.Kind == FileDialogKind.OpenFile)
            {
                await Task.Delay(35).ConfigureAwait(false);
                PostMessageW(target.Handle, WmCommand, IdOk, controls.OkButton);
                return new DialogJumpResult(true, false, $"已选择并打开「{fileName}」");
            }
            return new DialogJumpResult(true, false, $"已定位到「{fileName}」· 按 Enter 确认");
        }

        if (!string.IsNullOrEmpty(preservedFileName) && controls.FileNameEdit != 0 && IsWindow(controls.FileNameEdit))
        {
            await ApplyFileNameWithSettleAsync(target.Handle, controls.FileNameEdit, preservedFileName).ConfigureAwait(false);
            return new DialogJumpResult(true, false, $"已跳转到「{displayDir}」· 已保留文件名");
        }

        return new DialogJumpResult(true, false, $"已跳转到「{displayDir}」");
    }

    /// <summary>
    /// 在目录异步加载完成后写入文件名并把焦点切回文件名框，若加载过程冲掉了文本则补写一次。
    /// </summary>
    private static async Task ApplyFileNameWithSettleAsync(nint dialogHwnd, nint editHwnd, string fileName)
    {
        await Task.Delay(90).ConfigureAwait(false);
        if (!IsWindow(editHwnd)) return;
        SetControlText(editHwnd, fileName);
        await Task.Delay(55).ConfigureAwait(false);
        if (!IsWindow(editHwnd)) return;
        if (!string.Equals(ReadControlText(editHwnd), fileName, StringComparison.Ordinal))
            SetControlText(editHwnd, fileName);
        _ = PostMessageW(dialogHwnd, WmNextDlgCtl, editHwnd, 1);
        SelectFileNameStem(editHwnd, fileName);
    }

    private static async Task<bool> TryNavigateViaFileNameEditAsync(
        nint dialogHwnd,
        nint editHwnd,
        nint okButton,
        nint addressToolbar,
        string directoryPath)
    {
        // 追加尾随反斜杠，明确告知系统文件对话框这是目录切换而非文件名提交。
        var dirWithSlash = directoryPath.EndsWith('\\') ? directoryPath : directoryPath + "\\";
        if (!SetControlText(editHwnd, dirWithSlash))
            return false;

        if (!PostMessageW(dialogHwnd, WmCommand, IdOk, okButton))
            return false;

        // 轮询等待对话框清空/改写文件名框或地址栏更新到目标目录，避免固定长延迟或假成功。
        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(25).ConfigureAwait(false);
            if (!IsWindow(dialogHwnd)) return true;
            var current = ReadControlText(editHwnd);
            if (!string.Equals(current, dirWithSlash, StringComparison.OrdinalIgnoreCase))
                return true;
            if (addressToolbar != 0 && BreadcrumbMatchesDirectory(addressToolbar, directoryPath))
                return true;
        }

        // 若超时后框内仍残留目录串，说明宿主拦截了编辑框提交，清理后交由兜底通道处理。
        SetControlText(editHwnd, "");
        return false;
    }

    private static async Task<bool> TryNavigateViaAddressBarAsync(nint dialogHwnd, nint toolbarHwnd, string directoryPath)
    {
        if (!IsWindow(toolbarHwnd)) return false;

        // 点击面包屑工具栏空白右侧，使其展开为可编辑地址栏 Edit 控件。
        GetClientRect(toolbarHwnd, out var rect);
        var x = Math.Max(4, rect.Right - 8);
        var y = Math.Max(4, rect.Bottom / 2);
        var lParam = (nint)((y << 16) | (x & 0xFFFF));
        PostMessageW(toolbarHwnd, WmLButtonDown, 1, lParam);
        PostMessageW(toolbarHwnd, WmLButtonUp, 0, lParam);

        nint addressEdit = 0;
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(25).ConfigureAwait(false);
            addressEdit = FindAddressBarEdit(dialogHwnd);
            if (addressEdit != 0 && IsWindowVisible(addressEdit)) break;
        }
        if (addressEdit == 0 || !IsWindowVisible(addressEdit)) return false;

        if (!SetControlText(addressEdit, directoryPath)) return false;
        FocusControlInForeignDialog(addressEdit);
        // 携带标准 Enter 扫描码，确保地址栏 Edit 控件识别提交而非静默忽略。
        PostMessageW(addressEdit, WmKeyDown, VkReturn, 0x001C0001);
        PostMessageW(addressEdit, WmKeyUp, VkReturn, unchecked((nint)0xC01C0001));

        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(25).ConfigureAwait(false);
            if (!IsWindow(dialogHwnd)) return true;
            if (!IsWindowVisible(addressEdit) && BreadcrumbMatchesDirectory(toolbarHwnd, directoryPath))
                return true;
        }
        return false;
    }

    private static void FocusControlInForeignDialog(nint controlHwnd)
    {
        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(controlHwnd, out _);
        var attached = targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true);
        try { _ = SetFocus(controlHwnd); }
        finally { if (attached) AttachThreadInput(currentThread, targetThread, false); }
    }

    private static bool BreadcrumbMatchesDirectory(nint toolbarHwnd, string directoryPath)
    {
        var text = ReadControlText(toolbarHwnd);
        if (string.IsNullOrWhiteSpace(text)) return false;
        // 典型面包屑文案形如 "地址: D:\Example\Reports" 或 "Address: D:\Example\Reports"。
        var colonIndex = text.IndexOf(':');
        if (colonIndex >= 0 && colonIndex + 1 < text.Length)
        {
            var candidate = DialogJumpRules.NormalizeDirectoryPath(text[(colonIndex + 1)..]);
            if (candidate.Length > 0 && string.Equals(candidate, directoryPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return text.Contains(directoryPath, StringComparison.OrdinalIgnoreCase);
    }

    private static void BringDialogToForeground(nint dialogHwnd)
    {
        var foreground = GetForegroundWindow();
        if (foreground == dialogHwnd) return;

        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(dialogHwnd, out _);
        var fgThread = foreground != 0 ? GetWindowThreadProcessId(foreground, out _) : 0;

        var attachedFg = fgThread != 0 && fgThread != currentThread && AttachThreadInput(currentThread, fgThread, true);
        var attachedTarget = targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true);
        try
        {
            BringWindowToTop(dialogHwnd);
            SetForegroundWindow(dialogHwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg) AttachThreadInput(currentThread, fgThread, false);
        }
    }

    private sealed class DialogControlHandles
    {
        public nint FileNameEdit;
        public nint OkButton;
        public nint AddressToolbar;
    }

    private static DialogControlHandles LocateControls(nint dialogHwnd)
    {
        var handles = new DialogControlHandles
        {
            OkButton = GetDlgItem(dialogHwnd, IdOk)
        };

        var gc = GCHandle.Alloc(handles);
        try
        {
            EnumChildWindows(dialogHwnd, (child, lParam) =>
            {
                if (GCHandle.FromIntPtr(lParam).Target is not DialogControlHandles result)
                    return false;

                var cls = GetClassName(child);
                var ctrlId = GetDlgCtrlID(child);

                if (result.FileNameEdit == 0)
                {
                    if (string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ctrlId is 1148 or 1152 or 14148 || IsInsideFileNameCombo(child))
                            result.FileNameEdit = child;
                    }
                }

                if (result.OkButton == 0 && ctrlId == IdOk && string.Equals(cls, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    result.OkButton = child;
                }

                if (result.AddressToolbar == 0 && string.Equals(cls, "ToolbarWindow32", StringComparison.OrdinalIgnoreCase))
                {
                    var parent = GetParent(child);
                    if (parent != 0 && string.Equals(GetClassName(parent), "Breadcrumb Parent", StringComparison.Ordinal))
                        result.AddressToolbar = child;
                }

                return true;
            }, GCHandle.ToIntPtr(gc));
        }
        finally
        {
            gc.Free();
        }
        return handles;
    }

    private static bool IsInsideFileNameCombo(nint editHwnd)
    {
        var current = GetParent(editHwnd);
        for (var depth = 0; depth < 3 && current != 0; depth++)
        {
            var cls = GetClassName(current);
            if (string.Equals(cls, "Address Band Root", StringComparison.Ordinal) ||
                string.Equals(cls, "SearchEditBoxWrapperClass", StringComparison.Ordinal))
                return false;
            if (GetDlgCtrlID(current) is 1148 or 1152 ||
                string.Equals(cls, "FloatNotifySink", StringComparison.Ordinal))
                return true;
            current = GetParent(current);
        }
        return false;
    }

    private static nint FindAddressBarEdit(nint dialogHwnd)
    {
        nint found = 0;
        var gc = GCHandle.Alloc(new StrongBox(0));
        try
        {
            EnumChildWindows(dialogHwnd, (child, lParam) =>
            {
                var box = (StrongBox)GCHandle.FromIntPtr(lParam).Target!;
                if (!string.Equals(GetClassName(child), "Edit", StringComparison.OrdinalIgnoreCase))
                    return true;
                var parent = GetParent(child);
                for (var depth = 0; depth < 4 && parent != 0; depth++)
                {
                    if (string.Equals(GetClassName(parent), "Address Band Root", StringComparison.Ordinal))
                    {
                        box.Value = child;
                        return false;
                    }
                    parent = GetParent(parent);
                }
                return true;
            }, GCHandle.ToIntPtr(gc));
            found = ((StrongBox)gc.Target!).Value;
        }
        finally
        {
            gc.Free();
        }
        return found;
    }

    private sealed class StrongBox(nint value)
    {
        public nint Value = value;
    }

    private static bool SetControlText(nint hwnd, string text)
    {
        return SendMessageTimeoutW(hwnd, WmSetText, 0, text, 0x0002, 500, out _) != 0;
    }

    private static void SelectFileNameStem(nint editHwnd, string fileName)
    {
        var stem = DialogJumpRules.GetFileNameStemLength(fileName);
        _ = PostMessageW(editHwnd, EmSetSel, 0, stem);
    }

    private static unsafe string ReadControlText(nint hwnd)
    {
        if (SendMessageTimeoutW(hwnd, WmGetTextLength, 0, 0, 0x0002, 300, out var lenResult) == 0)
            return "";
        var len = (int)Math.Clamp((long)lenResult, 0, 1024);
        if (len == 0) return "";

        var buffer = new char[len + 1];
        fixed (char* ptr = buffer)
        {
            if (SendMessageTimeoutW(hwnd, WmGetText, (nuint)buffer.Length, (nint)ptr, 0x0002, 300, out var copied) == 0)
                return "";
            var actual = (int)Math.Clamp((long)copied, 0, len);
            return new string(buffer, 0, actual);
        }
    }

    private static unsafe string GetClassName(nint hwnd)
    {
        char* buffer = stackalloc char[64];
        var len = GetClassNameW(hwnd, buffer, 64);
        return len > 0 ? new string(buffer, 0, len) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int controlId);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(nint hwnd, char* buffer, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nuint wParam, string lParam, uint flags, uint timeoutMs, out nuint result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nuint wParam, nint lParam, uint flags, uint timeoutMs, out nuint result);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hwnd);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
