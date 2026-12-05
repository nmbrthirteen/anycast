using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace AnyCast;

// Small builders for the views laid out in code, so every page uses the same card, row, and button look.
static class UI
{
    public static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    public static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    public static TextBlock Glyph(string glyph, double size = 14) =>
        new() { Text = glyph, Style = Res<Style>("Icon"), FontSize = size };

    public static TextBlock Text(string text, string? style = null, double? size = null)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (style is not null) block.Style = Res<Style>(style);
        if (size is { } s) block.FontSize = s;
        return block;
    }

    public static Button Action(string title, Action action, bool primary = false)
    {
        var button = new Button { Content = title, Padding = new Thickness(14, 7, 14, 7), VerticalAlignment = VerticalAlignment.Center };
        if (primary) button.Style = Res<Style>("Primary");
        button.Click += (_, _) => action();
        return button;
    }

    public static Border Card(UIElement child, Thickness? margin = null) =>
        new() { Style = Res<Style>("Card"), Child = child, Margin = margin ?? new Thickness(0, 0, 0, 12) };

    // A row with a title, an optional detail line, and a control on the right.
    public static DockPanel Row(string title, string? detail, UIElement? trailing)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6), LastChildFill = true };
        if (trailing is not null)
        {
            DockPanel.SetDock(trailing, Dock.Right);
            if (trailing is FrameworkElement element) element.Margin = new Thickness(16, 0, 0, 0);
            row.Children.Add(trailing);
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Text(title));
        if (detail is not null) text.Children.Add(Text(detail, "Secondary", 12));
        row.Children.Add(text);
        return row;
    }

    public static CheckBox Toggle(string title, string property, object source, string? enabledBy = null)
    {
        var toggle = new CheckBox { Content = title, Margin = new Thickness(0, 6, 0, 6) };
        toggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(property) { Source = source, Mode = BindingMode.TwoWay });
        if (enabledBy is not null) toggle.SetBinding(UIElement.IsEnabledProperty, new Binding(enabledBy) { Source = source });
        return toggle;
    }

    public static ComboBox Choice(string property, object source, params (string Label, object Value)[] options)
    {
        var box = new ComboBox { MinWidth = 140, DisplayMemberPath = "Label", SelectedValuePath = "Value" };
        box.ItemsSource = options.Select(o => new { o.Label, o.Value }).ToList();
        box.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, new Binding(property) { Source = source, Mode = BindingMode.TwoWay });
        return box;
    }

    public static StackPanel Section(string? header, string? footer, params UIElement[] rows)
    {
        var section = new StackPanel();
        if (header is not null) section.Children.Add(Text(header, "SectionHeader"));
        else section.Children.Add(new Border { Height = 12 });
        section.Children.Add(Card(Stack(rows), new Thickness(0)));
        if (footer is not null) section.Children.Add(Text(footer, "Footer"));
        return section;
    }

    public static Brush Positive => Brushes.MediumSeaGreen;
}
