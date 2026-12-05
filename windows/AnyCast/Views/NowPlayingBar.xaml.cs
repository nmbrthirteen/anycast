using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AnyCast;

public partial class NowPlayingBar : UserControl
{
    private CastController? controller;
    private bool scrubbing;
    private bool updating;

    public NowPlayingBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (controller is not null) controller.PropertyChanged -= Changed;
            controller = DataContext as CastController;
            if (controller is not null) controller.PropertyChanged += Changed;
            Update();
        };
        SeekSlider.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => scrubbing = true), true);
        SeekSlider.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => FinishScrub()), true);
        SeekSlider.ValueChanged += (_, e) =>
        {
            if (scrubbing) Elapsed.Text = DLNAClient.Format(e.NewValue);
        };
        VolumeSlider.ValueChanged += (_, e) =>
        {
            if (!updating) controller?.SetVolume(Math.Round(e.NewValue));
        };
    }

    private void FinishScrub()
    {
        if (!scrubbing) return;
        scrubbing = false;
        controller?.Seek(SeekSlider.Value);
    }

    private void Changed(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        if (controller?.Plan is not { } plan) return;
        updating = true;
        KindIcon.Text = (plan.Mode, plan.Kind) switch
        {
            (CastMode.Mirror, _) => "\uEC15",
            (CastMode.Tab, _) => "\uE774",
            (_, MediaKind.Audio) => "\uE8D6",
            (_, MediaKind.Image) => "\uE91B",
            _ => "\uE7F4",
        };
        PlanTitle.Text = plan.Title;
        ModeLabel.Text = plan.Mode.Label();
        ModeLabel.ToolTip = plan.Mode.Detail();
        PauseGlyph.Text = controller.IsPlaying ? "\uE769" : "\uE768";
        SeekRow.Visibility = controller.CanSeek ? Visibility.Visible : Visibility.Collapsed;
        ModeDetail.Text = plan.Mode.Detail();
        ModeDetail.Visibility = controller.CanSeek ? Visibility.Collapsed : Visibility.Visible;
        if (!scrubbing)
        {
            SeekSlider.Maximum = Math.Max(controller.Duration, 1);
            SeekSlider.Value = controller.CurrentTime;
            Elapsed.Text = DLNAClient.Format(controller.CurrentTime);
        }
        Total.Text = DLNAClient.Format(controller.Duration);
        if (!VolumeSlider.IsMouseCaptureWithin) VolumeSlider.Value = controller.Volume;
        FallbackButton.Visibility = plan.Fallback is null ? Visibility.Collapsed : Visibility.Visible;
        updating = false;
    }

    private void TogglePause(object sender, RoutedEventArgs e) => controller?.TogglePause();
    private void Stop(object sender, RoutedEventArgs e) => controller?.Stop();
    private void UseFallback(object sender, RoutedEventArgs e) => controller?.UseFallback();
}
