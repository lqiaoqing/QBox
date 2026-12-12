using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记模块专属的精致矢量图标、无原生毛边圆角按钮与带图标/占位词/清空键的搜索框。
/// 仅用于速记内部控件，不修改软件全局样式或其他模块。
/// </summary>
internal static class NotesThemeHelpers
{
    public const string SearchGlyph = "M7,2 A5,5 0 1 0 7,12 A5,5 0 1 0 7,2 M11,11 L15.5,15.5";
    public const string ImageGlyph = "M2.5,3.5 H15.5 Q16.5,3.5 16.5,4.5 V13.5 Q16.5,14.5 15.5,14.5 H2.5 Q1.5,14.5 1.5,13.5 V4.5 Q1.5,3.5 2.5,3.5 Z M6,7.2 A1.2,1.2 0 1 0 6,7.21 M2.5,13 L6.2,9.5 L9,12 L11.5,9.5 L15.5,13";
    public const string BulletListGlyph = "M6.5,4.5 H15.5 M6.5,9 H15.5 M6.5,13.5 H15.5 M2.8,4.5 A0.8,0.8 0 1 0 2.8,4.51 M2.8,9 A0.8,0.8 0 1 0 2.8,9.01 M2.8,13.5 A0.8,0.8 0 1 0 2.8,13.51";
    public const string OrderedListGlyph = "M7,4.5 H15.5 M7,9 H15.5 M7,13.5 H15.5 M2.5,3.5 L3.8,3 V6 M2.3,8.2 Q3.5,7.3 4,8.2 Q4.2,9 2.3,10.2 H4.3 M2.3,12.5 H4.1 L3,13.6 Q4.3,13.8 4.1,14.8 Q3.5,15.4 2.2,14.9";
    public const string TodoGlyph = "M3,3 H15 Q16,3 16,4 V14 Q16,15 15,15 H3 Q2,15 2,14 V4 Q2,3 3,3 Z M5.8,9.2 L8,11.4 L12.4,6.8";
    public const string CodeGlyph = "M6.2,5 L2.5,9 L6.2,13 M11.8,5 L15.5,9 L11.8,13 M10,3.8 L8,14.2";
    public const string HighlightGlyph = "M11.5,3 L14.8,6.3 L8.2,12.9 H4.9 V9.6 Z M3.5,15.2 H14.5";
    public const string MoreDotsGlyph = "M4,9 A1.1,1.1 0 1 0 4,9.01 M9,9 A1.1,1.1 0 1 0 9,9.01 M14,9 A1.1,1.1 0 1 0 14,9.01";
    public const string PinGlyph = "M6,3 H12 L11,8 L13.5,10.5 V11.5 H9.5 V16 L9,16.5 L8.5,16 V11.5 H4.5 V10.5 L7,8 Z";
    public const string ExpandGlyph = "M10.5,2.5 H15.5 V7.5 M15.5,2.5 L10,8 M7.5,15.5 H2.5 V10.5 M2.5,15.5 L8,10";

    public static System.Windows.Shapes.Path CreateGlyph(string data, double size = 15, string brushKey = "WarmMuted", double thickness = 1.45)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        path.SetResourceReference(Shape.StrokeProperty, brushKey);
        return path;
    }

    /// <summary>
    /// 创建无 WPF 默认灰色毛边的圆角按钮模板，确保内部内容可按需左对齐或居中。
    /// </summary>
    public static ControlTemplate CreateFlatButtonTemplate(double cornerRadius = 7, HorizontalAlignment contentHorizontal = HorizontalAlignment.Center)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border), "PART_Surface");
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, contentHorizontal);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86, "PART_Surface"));
        template.Triggers.Add(hover);
        return template;
    }

    public static Button CreateIconButton(string? glyphData, string? textLabel, string tooltip, Action onClick, bool active = false, double size = 28)
    {
        var btn = new Button
        {
            Width = textLabel == null ? size : double.NaN,
            Height = size,
            Padding = textLabel == null ? new Thickness(0) : new Thickness(8, 0, 8, 0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Template = CreateFlatButtonTemplate(6)
        };
        if (active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        }

        if (glyphData != null)
            btn.Content = CreateGlyph(glyphData, 14.5, active ? "WarmSelectedText" : "WarmMuted");
        else
            btn.Content = new TextBlock { Text = textLabel, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        btn.Click += (_, _) => onClick();
        return btn;
    }

    public static Button CreatePillButton(string label, Action onClick, bool primary = false, bool accentSoft = false, bool danger = false, double cornerRadius = 7)
    {
        var btn = new Button
        {
            Content = label,
            FontSize = 12,
            FontWeight = primary || accentSoft ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(10, 4.5, 10, 4.5),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(primary || accentSoft ? 0 : 1),
            Template = CreateFlatButtonTemplate(cornerRadius)
        };
        if (primary)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmAccent");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmOnAccent");
        }
        else if (accentSoft)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else if (danger)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmDanger");
            btn.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        }
        else
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            btn.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>
    /// 构建带放大镜图标、占位提示文字与一键清空键的精致搜索框。
    /// </summary>
    public static (Border Container, TextBox Input) CreateSearchBox(string placeholder, Action<string> onChanged, double fontSize = 12.5, double height = 30)
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Height = height,
            Padding = new Thickness(9, 0, 6, 0)
        };
        container.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateGlyph(SearchGlyph, 13.5, "WarmMuted", 1.5);
        icon.Margin = new Thickness(0, 0, 7, 0);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var textHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var input = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = fontSize,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0)
        };
        input.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        input.SetResourceReference(TextBox.CaretBrushProperty, "WarmAccent");

        var hint = new TextBlock
        {
            Text = placeholder,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");

        textHost.Children.Add(input);
        textHost.Children.Add(hint);
        Grid.SetColumn(textHost, 1);
        grid.Children.Add(textHost);

        var clearBtn = new Button
        {
            Content = "×",
            Width = 20,
            Height = 20,
            FontSize = 13,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            Template = CreateFlatButtonTemplate(4)
        };
        clearBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        clearBtn.Click += (_, _) =>
        {
            input.Text = "";
            input.Focus();
        };
        Grid.SetColumn(clearBtn, 2);
        grid.Children.Add(clearBtn);

        input.TextChanged += (_, _) =>
        {
            var hasText = !string.IsNullOrEmpty(input.Text);
            hint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            clearBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            onChanged(input.Text);
        };
        input.GotKeyboardFocus += (_, _) => container.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        input.LostKeyboardFocus += (_, _) => container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        container.Child = grid;
        return (container, input);
    }
}
