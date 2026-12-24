using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    internal Bitmap RenderResult()
    {
        if (source == null || selection.IsEmpty) throw new InvalidOperationException("请先框选区域");
        // 只从冻结底图裁剪，显示缓冲包含控制点、工具栏和放大镜，不能作为导出源。
        var result = source.Crop(selection);
        try
        {
            using var g = Graphics.FromImage(result);
            DrawPointer(g, true);
            DrawMarks(g, true);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static DataObject CopyData(Bitmap image, MemoryStream png)
    {
        image.Save(png, ImageFormat.Png);
        png.Position = 0;
        var data = new DataObject();
        data.SetImage(image);
        data.SetData("PNG", false, png);
        return data;
    }

    internal static void SavePng(Bitmap image, string path)
    {
        // 先完整编码到同一目录，再替换用户已确认的目标，编码失败时保留旧文件。
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        bool created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                image.Save(output, ImageFormat.Png);
            }
            File.Move(temp, path, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void Output(bool save)
    {
        if (!interactive || !locked || gesture != Gesture.Idle) return;
        EndText(true);
        if (service != null) { Complete(save ? ActionKind.Save : ActionKind.Copy); return; }
        try
        {
            if (save)
            {
                using var dialog = new SaveFileDialog
                {
                    Filter = "PNG 图片 (*.png)|*.png", DefaultExt = "png", AddExtension = true,
                    FileName = $"QBox-{DateTime.Now:yyyyMMdd-HHmmss}.png", OverwritePrompt = true
                };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                using var image = RenderResult();
                SavePng(image, dialog.FileName);
            }
            else
            {
                using var image = RenderResult();
                using var png = new MemoryStream();
                Clipboard.SetDataObject(CopyData(image, png), true, 5, 60);
            }
            Close();
        }
        catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, save ? "保存失败" : "复制失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
