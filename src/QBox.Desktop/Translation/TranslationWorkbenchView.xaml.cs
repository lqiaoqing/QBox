using System.Windows.Controls;

namespace QBox.Desktop.Translation;

public partial class TranslationWorkbenchView : UserControl
{
    private readonly TranslationEditor _editor;

    internal TranslationWorkbenchView(TranslationEditor editor)
    {
        InitializeComponent();
        _editor = editor;
        EditorHost.Content = editor;
    }

    internal void Present(string text, bool preserveExistingWhenEmpty = false) => _editor.SetSource(text, translate: !string.IsNullOrWhiteSpace(text), preserveExistingWhenEmpty: preserveExistingWhenEmpty);
    internal void SetNotice(string message) => _editor.SetNotice(message);
    internal void RefreshOptions() => _editor.RefreshOptions();
    internal void RefreshInstalledComponents(bool retry) => _editor.RefreshInstalledComponents(retry && IsVisible);
    internal void CancelCurrent() => _editor.CancelCurrent();
}
