using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows.Applications;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public static class DesktopIconCatalog
{
    public static DesktopIcon[] Read() => ShellApartment.Run(() =>
    {
        var type = Type.GetTypeFromProgID("Shell.Application") ?? throw new IOException("Windows 桌面不可用");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic? desktop = null;
        dynamic? items = null;
        try
        {
            desktop = shell.NameSpace(0);
            if (desktop == null) throw new IOException("Windows 桌面不可用");
            items = desktop.Items();
            int count = items.Count;
            var result = new Dictionary<string, DesktopIcon>(StringComparer.OrdinalIgnoreCase);
            using var visibility = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel");
            for (var index = 0; index < count; index++)
            {
                dynamic? item = items.Item(index);
                if (item == null) continue;
                try
                {
                    string path = item.Path;
                    string name = item.Name;
                    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(name)) continue;
                    if (path.StartsWith("::{", StringComparison.Ordinal))
                    {
                        if (visibility?.GetValue(path[2..]) is not 1) result.TryAdd(path, new(name, path, IsShellItem: true));
                        continue;
                    }
                    if (!Path.IsPathFullyQualified(path)) continue;
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                            result.TryAdd(path, new(name, path, (attributes & FileAttributes.Directory) != 0));
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                finally { Marshal.FinalReleaseComObject((object)item); }
            }
            return result.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally
        {
            if (items != null) Marshal.FinalReleaseComObject((object)items);
            if (desktop != null) Marshal.FinalReleaseComObject((object)desktop);
            Marshal.FinalReleaseComObject((object)shell);
        }
    });
}
