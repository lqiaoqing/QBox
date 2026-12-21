using System.Globalization;

namespace QBox.Core.Organization;

public enum DesktopWidgetKind { Assistant, ClockWeather, Notes, Todo }
public enum NoteColor { Sand, Sky, Gray, Dark }

public sealed record DesktopAssistantAppearance(string? ColorHex = null, double? Opacity = null)
{
    internal bool IsValid => (ColorHex == null || ColorHex.Length == 6 && ColorHex.All(Uri.IsHexDigit)) &&
        (Opacity == null || Opacity is >= .25 and <= 1);
}

public sealed record DesktopWidgetPlacement(string? Monitor, double Left, double Top, double Width, double Height,
    bool Collapsed = false, bool Locked = false, string? MonitorDeviceId = null);

/// <summary>
/// 桌面助手默认布局尺寸与旧版升级规则：3×3 九宫格默认 320×354，旧版 4×2 默认高度为 298。
/// </summary>
public static class DesktopAssistantLayoutDefaults
{
    public const int DefaultWidth = 320;
    public const int DefaultHeight = 354;
    public const int LegacyDefaultHeight = 298;

    /// <summary>仅把仍是旧版默认尺寸（320×298）的助手高度调整为 354，保留位置、折叠与锁定状态。</summary>
    public static DesktopWidgetPlacement? MigrateLegacyDefault(DesktopWidgetPlacement? placement) =>
        placement is { Width: DefaultWidth, Height: LegacyDefaultHeight }
            ? placement with { Height = DefaultHeight }
            : placement;
}

public sealed record DesktopStickyNote(Guid Id, string Title, string Content, NoteColor Color,
    DesktopWidgetPlacement Placement, DateTimeOffset UpdatedUtc, bool Visible = true);

public sealed record DesktopTodoItem(Guid Id, string Text, bool Completed, DateTimeOffset CreatedUtc, DateTimeOffset? CompletedUtc = null);

public sealed record DesktopTodoList(Guid Id, string Title, DesktopTodoItem[] Items,
    DesktopWidgetPlacement Placement, bool ShowCompleted = true, bool Visible = true);

public sealed record DesktopWidgetsConfig(bool ShowAssistant, bool ShowClockWeather, bool WeatherEnabled,
    DesktopWidgetPlacement? AssistantPlacement, bool ShowNotes, bool ShowTodo, DesktopStickyNote[] Notes, DesktopTodoList[] Todos,
    DesktopAssistantAppearance? AssistantAppearance = null)
{
    public static DesktopWidgetsConfig Empty => new(false, false, false, null, true, true, [], []);

    public DesktopWidgetsConfig NormalizeLegacyVisibility()
    {
        if (ShowNotes && ShowTodo && Notes.All(note => note.Visible) && Todos.All(todo => todo.Visible)) return this;
        // 历史总开关也表示隐藏。保留有实际内容的项目，清理过去关窗留下的空白项。
        return this with
        {
            Notes = Notes.Where(note => (ShowNotes && note.Visible) || HasNoteContent(note))
                .Select(note => note with { Visible = true }).ToArray(),
            Todos = Todos.Where(todo => (ShowTodo && todo.Visible) || todo.Items.Length != 0)
                .Select(todo => todo with { Visible = true }).ToArray(),
            ShowNotes = true,
            ShowTodo = true
        };
    }

    public static bool HasNoteContent(DesktopStickyNote note) =>
        !string.IsNullOrWhiteSpace(note.Title) || !string.IsNullOrWhiteSpace(note.Content);
}

public static class DesktopLunarDate
{
    private static readonly string[] Months = ["正", "二", "三", "四", "五", "六", "七", "八", "九", "十", "冬", "腊"];
    private static readonly string[] Digits = ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十"];

    public static string Format(DateTime localDate)
    {
        var calendar = new ChineseLunisolarCalendar();
        if (localDate < calendar.MinSupportedDateTime || localDate > calendar.MaxSupportedDateTime) return "";
        var month = calendar.GetMonth(localDate);
        var leap = calendar.GetLeapMonth(calendar.GetYear(localDate));
        var day = calendar.GetDayOfMonth(localDate);
        // 闰月在 .NET 日历中多占一个月份序号，显示名称沿用前一个月。
        var monthName = Months[month - 1 - (leap > 0 && month >= leap ? 1 : 0)];
        var dayName = day switch
        {
            <= 10 => "初" + Digits[day - 1], < 20 => "十" + Digits[day - 11],
            20 => "二十", < 30 => "廿" + Digits[day - 21], _ => "三十"
        };
        return (month == leap ? "闰" : "") + monthName + "月" + dayName;
    }
}
