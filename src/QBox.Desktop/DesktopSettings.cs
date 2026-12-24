using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QBox.Core.Capture;
using QBox.Core.Clipboard;
using QBox.Core.Input;
using QBox.Core.Organization;
using QBox.Core.Translation;

namespace QBox.Desktop;

internal static class DesktopDefaults
{
#if QBOX_GLOBAL_NAME_SHARING
    public const string StateFolder = "QBox.GlobalTrial";
    public const string DisplayName = "QBox 全局共享试用";
    public const string Hotkey = "Ctrl+Alt+Space";
    public const bool AutoUpdate = false;
    public const string SearchEngine = "csharp";
#else
    public const string StateFolder = "QBox";
    public const string DisplayName = "QBox";
    public const string Hotkey = "DoubleCtrl";
    public const bool AutoUpdate = true;
    public const string SearchEngine = "csharp";
#endif
    public const string ClipboardHotkey = "Ctrl+Oem3";
    public const string CaptureHotkey = "Ctrl+D1";
    public const string PinClipboardHotkey = "Ctrl+Shift+D1";
    public const string TranslateHotkey = "Ctrl+D2";
    public const string NotesHotkey = "Ctrl+D3";
    public const string DialogJumpHotkey = "Ctrl+G";
    public const string TranslateOpenAiBaseUrl = "https://api.deepseek.com/v1";
}

public sealed record DesktopSettings(
    int Version = 1,
    string? IndexDirectory = null,
    string Hotkey = DesktopDefaults.Hotkey,
    bool AutoUpdate = DesktopDefaults.AutoUpdate,
    bool ResultShortcuts = false,
    string ClipboardHotkey = DesktopDefaults.ClipboardHotkey,
    int ClipboardMaxEntries = ClipboardLimits.DefaultMaxEntries,
    int ClipboardRetentionDays = ClipboardLimits.DefaultRetentionDays,
    double? ClipboardQuickLeft = null,
    double? ClipboardQuickTop = null,
    string CaptureHotkey = DesktopDefaults.CaptureHotkey,
    string PinClipboardHotkey = DesktopDefaults.PinClipboardHotkey,
    string? CaptureSaveDirectory = null,
    int CaptureHistoryMaxEntries = CaptureHistoryStore.DefaultMaxEntries,
    bool UseEnhancedOcrEngine = false,
    string TranslateHotkey = DesktopDefaults.TranslateHotkey,
    bool TranslateGrabSelection = true,
    bool TranslateAllowOnline = false,
    string TranslatePrimaryEngine = TranslationEngineIds.OfflineHyMt,
    string TranslateCompareEngine = TranslationEngineIds.OnlineBing,
    bool TranslateCompareEnabled = false,
    int TranslateIdleMinutes = 3,
    string TranslateOfflineBackend = "auto",
    double? TranslateQuickLeft = null,
    double? TranslateQuickTop = null,
    string TranslateDeepLApiKey = "",
    string TranslateOpenAiBaseUrl = DesktopDefaults.TranslateOpenAiBaseUrl,
    string TranslateOpenAiApiKey = "",
    string TranslateOpenAiModel = "deepseek-chat",
    string TranslateOpenAiPrompt = "",
    string Appearance = QBoxTheme.Light,
    string NotesHotkey = DesktopDefaults.NotesHotkey,
    string? NotesStorageDirectory = null,
    double? NotesQuickLeft = null,
    double? NotesQuickTop = null,
    string NotesDraft = "",
    bool DialogJumpEnabled = true,
    bool DialogJumpShowBar = true,
    string DialogJumpHotkey = DesktopDefaults.DialogJumpHotkey,
    string DialogJumpFileAction = QBox.Core.DialogJump.DialogJumpRules.ActionFill,
    bool RadialMenuEnabled = true,
    string RadialMenuControlKey = RadialMenuItems.DefaultControlKey,
    int RadialMenuHoldMilliseconds = RadialMenuItems.DefaultHoldMilliseconds,
    bool RadialMenuAnimationEnabled = true,
    string[]? RadialMenuOrder = null,
    string[]? RadialMenuHidden = null,
    bool NotesSidebarCollapsed = false,
    bool RadialMenuCtrlDefaultMigrated = false,
    string? LastPromptedUpdateVersion = null,
    bool NotesSyncEnabled = false,
    string NotesSyncDeviceAlias = "电脑 A",
    string? PreferredEditorPath = null,
    string[]? PinnedToolCommands = null,
    string[]? ClipboardExcludedApps = null,
    int ClipboardImageRetentionDays = 0);

public sealed record DesktopOptions(string StateDirectory, string? IndexDirectory, bool StartHidden, string? WorkerJob,
    bool WatchWorker = false, string SearchEngine = DesktopDefaults.SearchEngine, DesktopAction? OrganizerAction = null,
    bool NotesSqliteStage1 = false)
{
    public static DesktopOptions Parse(string[] args)
    {
        var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DesktopDefaults.StateFolder);
        string? indexes = null, workerJob = null;
        var hidden = false; var watch = false; var stage1Sqlite = false; var engine = DesktopDefaults.SearchEngine;
        DesktopAction? organizerAction = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--start-hidden") { hidden = true; continue; }
            if (args[i] == "--watch-worker") { watch = true; continue; }
            if (args[i] == "--notes-sqlite-stage1") { stage1Sqlite = true; continue; }
            var key = args[i];
            if (key is not ("--state-directory" or "--index-directory" or "--sync-worker" or "--search-engine" or "--desktop-action") || ++i == args.Length)
                throw new ArgumentException($"无效的启动参数：{key}");
            if (key == "--state-directory") state = args[i];
            else if (key == "--index-directory") indexes = args[i];
            else if (key == "--search-engine") engine = args[i];
            else if (key == "--desktop-action")
            {
                var argument = args[i] == "collect-loose" ? "organize" : args[i];
                var command = DesktopActions.Commands.FirstOrDefault(item => item.Argument == argument);
                if (command.Argument == null || organizerAction != null) throw new ArgumentException("无效的桌面整理命令");
                organizerAction = command.Action;
            }
            else workerJob = args[i];
        }
        if (engine is not ("csharp" or "rust"))
            throw new ArgumentException("--search-engine 只能是 csharp 或 rust");
        if (organizerAction != null && (workerJob != null || watch)) throw new ArgumentException("索引进程不能执行桌面整理命令");
        return new(Path.GetFullPath(state), indexes == null ? null : Path.GetFullPath(indexes), hidden || organizerAction != null,
            workerJob == null ? null : Path.GetFullPath(workerJob), watch, engine, organizerAction, stage1Sqlite);
    }
}

internal sealed class DesktopStore(string stateDirectory)
{
    private const string ProtectedKeyPrefix = "dpapi:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string DirectoryPath { get; } = stateDirectory;
    private string SettingsPath => Path.Combine(DirectoryPath, "settings.json");
    public string? LoadError { get; private set; }
    public bool SettingsUnavailable { get; private set; }

    public DesktopSettings Load()
    {
        try
        {
            // 兼容外部工具（如 PowerShell 5.1）写入的 UTF-8 BOM。
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(SettingsPath);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                bytes = bytes[3..];
            var settings = JsonSerializer.Deserialize<DesktopSettings>(bytes, Json);
            if (settings == null || settings.Version != 1) throw new InvalidDataException("设置文件版本无效");
            // 兼容旧版 settings.json 缺省字段：null 视为未配置回退默认，"" 视为显式禁用。
            var normalized = Normalize(settings, out var radialMigrated);
            // 1.3.54 一次性迁移完成后立即写回标记，避免下次启动重复覆盖用户后续手动选择。
            if (radialMigrated) TryPersistMigration(normalized);
            return normalized;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Normalize(new(), out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // 默认值只能维持本次运行，不能据此删除旧历史或覆盖用户配置。
            SettingsUnavailable = true;
            LoadError = "设置无法读取，已保留原文件并暂停自动清理历史。请恢复设置文件后重启。";
            Log(error);
            return Normalize(new(), out _);
        }
    }

    private void TryPersistMigration(DesktopSettings settings)
    {
        try { Save(settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { Log(error); }
    }

    private DesktopSettings Normalize(DesktopSettings settings, out bool radialMigrated)
    {
        // 轮盘顺序去重、忽略未知 ID、补齐缺项，全隐藏时恢复默认顺序与全部显示。
        var radial = RadialMenuItems.Normalize(settings.RadialMenuOrder, settings.RadialMenuHidden);
        // 1.3.54 首次升级：原右键用户切换为左右 Ctrl / 0.5 秒，Ctrl 用户保留侧别与自定义时长。
        radialMigrated = !settings.RadialMenuCtrlDefaultMigrated;
        var controlKey = settings.RadialMenuControlKey;
        var holdMilliseconds = settings.RadialMenuHoldMilliseconds;
        if (radialMigrated)
            (controlKey, holdMilliseconds) = RadialMenuItems.MigrateRightMouseToCtrlDefault(controlKey, holdMilliseconds);
        return settings with
        {
            ClipboardHotkey = settings.ClipboardHotkey ?? DesktopDefaults.ClipboardHotkey,
            ClipboardMaxEntries = settings.ClipboardMaxEntries <= 0 ? ClipboardLimits.DefaultMaxEntries : Math.Clamp(settings.ClipboardMaxEntries, 10, 5000),
            ClipboardRetentionDays = settings.ClipboardRetentionDays <= 0 ? ClipboardLimits.DefaultRetentionDays : Math.Clamp(settings.ClipboardRetentionDays, 1, 3650),
            CaptureHotkey = settings.CaptureHotkey ?? DesktopDefaults.CaptureHotkey,
            PinClipboardHotkey = settings.PinClipboardHotkey ?? DesktopDefaults.PinClipboardHotkey,
            CaptureHistoryMaxEntries = settings.CaptureHistoryMaxEntries > 0
                ? settings.CaptureHistoryMaxEntries : CaptureHistoryStore.DefaultMaxEntries,
            TranslateHotkey = HotkeyRegistration.IsValidTranslateSetting(settings.TranslateHotkey)
                ? settings.TranslateHotkey : DesktopDefaults.TranslateHotkey,
            TranslatePrimaryEngine = NormalizeTranslationEngine(settings.TranslatePrimaryEngine, TranslationEngineIds.OfflineHyMt),
            TranslateCompareEngine = settings.TranslateCompareEngine == ""
                ? "" : NormalizeTranslationEngine(settings.TranslateCompareEngine, TranslationEngineIds.OnlineBing),
            TranslateIdleMinutes = settings.TranslateIdleMinutes <= 0 ? 3 : Math.Clamp(settings.TranslateIdleMinutes, 1, 60),
            TranslateOfflineBackend = settings.TranslateOfflineBackend is "auto" or "cpu" or "vulkan"
                ? settings.TranslateOfflineBackend : "auto",
            TranslateDeepLApiKey = ReadTranslationKey(settings.TranslateDeepLApiKey),
            TranslateOpenAiApiKey = ReadTranslationKey(settings.TranslateOpenAiApiKey),
            TranslateOpenAiBaseUrl = settings.TranslateOpenAiBaseUrl ?? DesktopDefaults.TranslateOpenAiBaseUrl,
            TranslateOpenAiModel = settings.TranslateOpenAiModel ?? "deepseek-chat",
            TranslateOpenAiPrompt = settings.TranslateOpenAiPrompt ?? "",
            NotesHotkey = settings.NotesHotkey ?? DesktopDefaults.NotesHotkey,
            NotesDraft = settings.NotesDraft ?? "",
            DialogJumpHotkey = settings.DialogJumpHotkey ?? DesktopDefaults.DialogJumpHotkey,
            DialogJumpFileAction = QBox.Core.DialogJump.DialogJumpRules.NormalizeFileActionSetting(settings.DialogJumpFileAction),
            RadialMenuControlKey = RadialMenuItems.NormalizeControlKey(controlKey),
            RadialMenuHoldMilliseconds = RadialMenuItems.NormalizeHoldMilliseconds(holdMilliseconds),
            RadialMenuOrder = radial.Order,
            RadialMenuHidden = radial.Hidden,
            RadialMenuCtrlDefaultMigrated = true,
            LastPromptedUpdateVersion = string.IsNullOrWhiteSpace(settings.LastPromptedUpdateVersion)
                ? null : settings.LastPromptedUpdateVersion.Trim()
        };
    }

    private static string NormalizeTranslationEngine(string? engine, string fallback) => engine switch
    {
        TranslationEngineIds.OfflineHyMt or TranslationEngineIds.OnlineBing
            or TranslationEngineIds.OnlineGoogle or TranslationEngineIds.OnlineDeepL or TranslationEngineIds.OnlineOpenAi => engine,
        _ => fallback
    };

    public void Save(DesktopSettings settings)
    {
        if (SettingsUnavailable) throw new IOException(LoadError);
        try
        {
            WriteJson(SettingsPath, settings with
            {
                TranslateDeepLApiKey = ProtectTranslationKey(settings.TranslateDeepLApiKey),
                TranslateOpenAiApiKey = ProtectTranslationKey(settings.TranslateOpenAiApiKey)
            });
        }
        catch (CryptographicException error)
        {
            throw new IOException("无法保护翻译服务凭据，设置文件未更新。", error);
        }
    }

    private string ReadTranslationKey(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(ProtectedKeyPrefix, StringComparison.Ordinal)) return value ?? "";
        try
        {
            var ciphertext = Convert.FromBase64String(value[ProtectedKeyPrefix.Length..]);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            LoadError = "翻译 API Key 无法读取，请在翻译设置中重新填写。";
            Log(error);
            return "";
        }
    }

    private static string ProtectTranslationKey(string key) =>
        string.IsNullOrEmpty(key) ? "" : ProtectedKeyPrefix +
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
    public static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Log(Exception error)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.AppendAllText(Path.Combine(DirectoryPath, "errors.log"), $"{DateTimeOffset.Now:O} {error}{Environment.NewLine}");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    public string ResolveIndexDirectory(DesktopOptions options, DesktopSettings settings)
    {
        if (options.IndexDirectory != null) return options.IndexDirectory;
        if (!string.IsNullOrWhiteSpace(settings.IndexDirectory)) return Path.GetFullPath(settings.IndexDirectory);
#if QBOX_GLOBAL_NAME_SHARING
        // 试用版默认只读写自己的缓存，不能自动选中标准版的工作区索引。
        return Path.Combine(DirectoryPath, "indexes");
#else
        // 工作区发布版复用已经验证的索引，移动程序后则使用用户数据目录。
        var nearby = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "work", "indexes"));
        return System.IO.Directory.Exists(nearby) ? nearby : Path.Combine(DirectoryPath, "indexes");
#endif
    }
}
