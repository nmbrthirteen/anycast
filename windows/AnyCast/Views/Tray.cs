using System.ComponentModel;
using System.Windows.Forms;

namespace AnyCast;

// The Windows counterpart of the Mac menu bar item.
sealed class Tray : IDisposable
{
    private readonly NotifyIcon icon;
    private readonly CastController controller;
    private readonly Updater updater;

    public Tray(CastController controller, Updater updater)
    {
        this.controller = controller;
        this.updater = updater;
        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => Build(menu);
        icon = new NotifyIcon
        {
            Icon = Environment.ProcessPath is { } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : System.Drawing.SystemIcons.Application,
            Text = "AnyCast",
            ContextMenuStrip = menu,
            Visible = Prefs.Shared.ShowInTray,
        };
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) App.ShowMain(); };
        Build(menu);
        Prefs.Shared.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Prefs.ShowInTray)) icon.Visible = Prefs.Shared.ShowInTray;
        };
        controller.PropertyChanged += Changed;
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CastController.Plan) or nameof(CastController.Renderer))
        {
            var text = controller.Plan is { } plan ? $"AnyCast: {plan.Title}" : controller.Renderer is { } tv ? $"AnyCast, {tv.Name}" : "AnyCast";
            icon.Text = text.Length > 63 ? text[..63] : text;
        }
    }

    private void Build(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add("Cast front browser tab", null, (_, _) => controller.CastCurrentTab());

        var send = new ToolStripMenuItem("Send playing video to TV");
        foreach (var app in controller.PlayingApps) send.DropDownItems.Add(app.Name, null, (_, _) => controller.SendToTV(app));
        if (controller.PlayingApps.Count == 0) send.DropDownItems.Add(new ToolStripMenuItem("Nothing is playing") { Enabled = false });
        if (controller.OtherApps.Count > 0)
        {
            send.DropDownItems.Add(new ToolStripSeparator());
            send.DropDownItems.Add(new ToolStripMenuItem("Other apps") { Enabled = false });
            foreach (var app in controller.OtherApps) send.DropDownItems.Add(app.Name, null, (_, _) => controller.SendToTV(app));
        }
        menu.Items.Add(send);

        menu.Items.Add(controller.TvScreenOn ? "Turn off TV screen" : "Turn on TV screen", null, (_, _) =>
        {
            if (controller.TvScreenOn) controller.Stop();
            else controller.StartTVScreen();
        });
        menu.Items.Add("Mirror a window", null, (_, _) => controller.StartMirrorWithPicker());
        menu.Items.Add("Low-delay cast (Miracast)", null, (_, _) => Shell.OpenCastPanel());
        if (controller.Plan is not null)
        {
            menu.Items.Add(new ToolStripSeparator());
            if (controller.CanPause) menu.Items.Add(controller.IsPlaying ? "Pause" : "Play", null, (_, _) => controller.TogglePause());
            menu.Items.Add("Stop casting", null, (_, _) => controller.Stop());
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open AnyCast", null, (_, _) => App.ShowMain());
        menu.Items.Add("Settings", null, (_, _) => App.ShowSettings());
        if (updater.State is UpdateState.Ready ready)
            menu.Items.Add($"Restart to update to {ready.Version}", null, (_, _) => updater.Install());
        else
            menu.Items.Add("Check for updates", null, async (_, _) => await updater.Check(installAutomatically: false));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit AnyCast", null, (_, _) => App.Quit());
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
    }
}
