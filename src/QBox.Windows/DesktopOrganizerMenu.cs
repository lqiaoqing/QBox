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

    public static void SetEnabled(bool enabled, string executable)
    {
        using var shell = enabled ? Registry.CurrentUser.CreateSubKey(DesktopShell) :
            Registry.CurrentUser.OpenSubKey(DesktopShell, writable: true);
        if (shell == null) return;
        Write(shell, enabled, executable);
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    public static void Write(RegistryKey shell, bool enabled, string executable)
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
        using var commands = menu.CreateSubKey(@"ExtendedSubCommandsKey\Shell");
        for (var index = 0; index < DesktopActions.Commands.Length; index++)
        {
            var action = DesktopActions.Commands[index];
            using var item = commands.CreateSubKey($"{index + 1}.{action.Argument}");
            item.SetValue("MUIVerb", action.Label);
            using var command = item.CreateSubKey("command");
            command.SetValue("", $"\"{executable}\" --desktop-action {action.Argument}");
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
