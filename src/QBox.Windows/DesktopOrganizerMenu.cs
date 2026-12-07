using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using QBox.Core.Organization;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public static class DesktopOrganizerMenu
{
    private const string KeyName = "QBox.DesktopOrganizer";
    private const string Owner = "QBox.DesktopOrganizer.v1";
    private const string DesktopShell = @"Software\Classes\DesktopBackground\Shell";
    private const string Cascade = "ExtendedSubCommandsKey";

    public static void SetEnabled(bool enabled, string executable, bool arrangementActive = false)
    {
        using var shell = enabled ? Registry.CurrentUser.CreateSubKey(DesktopShell) :
            Registry.CurrentUser.OpenSubKey(DesktopShell, writable: true);
        if (shell == null) return;
        Write(shell, enabled, executable, arrangementActive);
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    public static void Write(RegistryKey shell, bool enabled, string executable, bool arrangementActive = false)
    {
        if (enabled && (!Path.IsPathFullyQualified(executable) ||
                        !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请使用 QBox.exe 启用桌面右键菜单");
        using (var existing = shell.OpenSubKey(KeyName))
        {
            if (existing != null && !Equals(existing.GetValue("QBoxOwner"), Owner))
                throw new IOException("同名桌面菜单已存在，未更改");
        }
        if (!enabled)
        {
            shell.DeleteSubKeyTree(KeyName, throwOnMissingSubKey: false);
            return;
        }
        using var menu = shell.CreateSubKey(KeyName);
        menu.SetValue("QBoxOwner", Owner);
        menu.SetValue("MUIVerb", "QBox 桌面整理");
        menu.SetValue("Icon", "\"" + executable + "\",0");
        if (!arrangementActive)
        {
            // 未整理时注册为一个可点击的命令，原样升级已有的级联入口。
            WriteCommand(menu, executable, "organize");
            menu.DeleteSubKeyTree(Cascade, throwOnMissingSubKey: false);
            return;
        }

        using var commands = menu.CreateSubKey(Cascade + @"\Shell");
        // 清除上一状态留下的格子命令，保留 QBox 自己的注册表菜单所有权。
        var visible = DesktopActions.Commands.Where(item =>
            item.Action is not (DesktopAction.ToggleClockWeather or DesktopAction.ToggleNotes or DesktopAction.ToggleTodo)).ToArray();
        foreach (var name in commands.GetSubKeyNames()) commands.DeleteSubKeyTree(name);
        for (var index = 0; index < visible.Length; index++)
        {
            var action = visible[index];
            using var item = commands.CreateSubKey($"{index + 1}.{action.Argument}");
            item.SetValue("MUIVerb", action.Label);
            WriteCommand(item, executable, action.Argument);
        }
        menu.DeleteSubKeyTree("command", throwOnMissingSubKey: false);
    }

    private static void WriteCommand(RegistryKey menu, string executable, string action)
    {
        using var command = menu.CreateSubKey("command");
        command.SetValue("", $"\"{executable}\" --desktop-action {action}");
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
