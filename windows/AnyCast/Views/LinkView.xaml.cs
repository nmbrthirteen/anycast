using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AnyCast;

public partial class LinkView : UserControl
{
    public LinkView()
    {
        InitializeComponent();
        CastButton.IsEnabled = false;
        Loaded += (_, _) =>
        {
            if (Link.Text.Length == 0 && Clipboard() is { } clip && clip.StartsWith("http")) Link.Text = clip;
        };
    }

    private static string? Clipboard()
    {
        try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText().Trim() : null; }
        catch (Exception) { return null; }
    }

    private void Cast(object sender, RoutedEventArgs e) => App.Controller.CastLink(Link.Text);
    private void Paste(object sender, RoutedEventArgs e) => Link.Text = Clipboard() ?? Link.Text;
    private void LinkChanged(object sender, TextChangedEventArgs e) => CastButton.IsEnabled = Link.Text.Length > 0;

    private void LinkKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) App.Controller.CastLink(Link.Text);
    }
}
