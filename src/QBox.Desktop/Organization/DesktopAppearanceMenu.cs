using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace QBox.Desktop.Organization;

internal static class DesktopAppearanceMenu
{
    internal static void Add(ItemsControl target, string selected, double opacity, string accessibleName,
        Action<string> setColor, Action<double> previewOpacity, Action saveOpacity)
    {
        var panel = new StackPanel { Width = 215, Margin = new(5) };
        var colors = new UniformGrid { Columns = 5, Margin = new(0, 0, 0, 8) };
        var swatches = new (string Hex, string Name)[]
        {
            ("242C38", "墨蓝"), ("9D443B", "陶红"), ("785381", "梅紫"), ("375E9A", "群青"), ("65936D", "松绿"),
            ("E3EAF3", "浅灰"), ("CF8DA6", "藕粉"), ("765348", "暖棕"), ("38778C", "湖蓝"), ("34867A", "青绿")
        };
        var choices = new List<(Button Button, string Hex)>();
        void MarkSelection()
        {
            foreach (var (button, hex) in choices)
                button.BorderBrush = hex == selected ? Brushes.White : Brushes.Transparent;
        }
        foreach (var (hex, name) in swatches)
        {
            var swatch = new Button { Width = 34, Height = 27, Margin = new(2), Background = ColorBrush(hex), ToolTip = name,
                BorderThickness = new(2) };
            swatch.Template = new ControlTemplate(typeof(Button)) { VisualTree = PaletteSwatchTemplate() };
            System.Windows.Automation.AutomationProperties.SetName(swatch, name);
            choices.Add((swatch, hex));
            swatch.Click += (_, e) =>
            {
                selected = hex;
                setColor(hex);
                MarkSelection();
                e.Handled = true;
            };
            colors.Children.Add(swatch);
        }
        MarkSelection();
        panel.Children.Add(colors);

        var valueLabel = new TextBlock { Text = $"不透明度 {(int)Math.Round(opacity * 100)}%", FontSize = 12 };
        var slider = new Slider { Minimum = .25, Maximum = 1, Value = opacity, TickFrequency = .25,
            SmallChange = .01, LargeChange = .25, TickPlacement = TickPlacement.BottomRight, IsMoveToPointEnabled = true };
        System.Windows.Automation.AutomationProperties.SetName(slider, accessibleName);
        slider.ValueChanged += (_, e) =>
        {
            var value = Math.Round(e.NewValue, 2);
            valueLabel.Text = $"不透明度 {(int)Math.Round(value * 100)}%";
            previewOpacity(value);
        };
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => saveOpacity()));
        slider.PreviewMouseLeftButtonUp += (_, _) => saveOpacity();
        slider.LostKeyboardFocus += (_, _) => saveOpacity();
        var marks = new Canvas { Height = 14 };
        var labels = new[] { "25", "50", "75", "100" }.Select(percent => new TextBlock { Text = percent, FontSize = 10 }).ToArray();
        foreach (var label in labels) marks.Children.Add(label);
        void PlaceMarks()
        {
            if (slider.Template?.FindName("PART_Track", slider) is not Track { Thumb: { } thumb } track ||
                track.ActualWidth <= thumb.ActualWidth) return;
            // 刻度对齐滑块中心的实际行程，两端需扣除半个滑块宽度。
            var start = track.TranslatePoint(new Point(thumb.ActualWidth / 2, 0), marks).X;
            var travel = track.ActualWidth - thumb.ActualWidth;
            for (var index = 0; index < labels.Length; index++)
            {
                var label = labels[index];
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, start + travel * index / (labels.Length - 1) - label.DesiredSize.Width / 2);
            }
        }
        slider.Loaded += (_, _) => PlaceMarks();
        marks.SizeChanged += (_, _) => PlaceMarks();
        panel.Children.Add(valueLabel);
        panel.Children.Add(slider);
        panel.Children.Add(marks);
        target.Items.Add(new MenuItem { Header = panel, StaysOpenOnClick = true });
    }

    private static FrameworkElementFactory PaletteSwatchTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        return border;
    }

    private static SolidColorBrush ColorBrush(string hex) => new((Color)ColorConverter.ConvertFromString("#" + hex));
}
