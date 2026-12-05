using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AnyCast;

static class Store
{
    private static readonly string FilePath = Path.Combine(Paths.Data, "settings.json");
    private static readonly object Gate = new();
    private static readonly JsonObject Values = Load();

    private static JsonObject Load()
    {
        try { return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new JsonObject(); }
        catch (Exception) { return new JsonObject(); }
    }

    public static T Get<T>(string key, T fallback)
    {
        lock (Gate)
        {
            try { return Values[key] is { } node ? node.GetValue<T>() : fallback; }
            catch (Exception) { return fallback; }
        }
    }

    public static bool Has(string key)
    {
        lock (Gate) return Values[key] is not null;
    }

    public static string[] GetList(string key)
    {
        lock (Gate) return Values[key] is JsonArray array ? array.Select(n => n?.GetValue<string>() ?? "").ToArray() : [];
    }

    public static void Set<T>(string key, T? value)
    {
        lock (Gate)
        {
            Values[key] = value is null ? null : JsonValue.Create(value);
            Save();
        }
    }

    public static void SetList(string key, IEnumerable<string> values)
    {
        lock (Gate)
        {
            Values[key] = new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
            Save();
        }
    }

    // Written to a sibling first, so a crash mid-write never leaves half a settings file.
    private static void Save()
    {
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, Values.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, overwrite: true);
    }
}

sealed class Prefs : INotifyPropertyChanged
{
    public static readonly Prefs Shared = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    public int MaxHeight { get => Get(1080); set => Set(value); }
    public bool PlaysHEVC { get => Get(false); set => Set(value); }
    public int MirrorFPS { get => Get(30); set => Set(value); }
    public int MirrorBitrate { get => Get(8); set => Set(value); }
    public bool MirrorCursor { get => Get(true); set => Set(value); }
    public bool MirrorAudio { get => Get(true); set => Set(value); }
    public bool LidClosed { get => Get(false); set => Set(value); }
    public bool PauseBrowser { get => Get(true); set => Set(value); }
    public bool ResumePosition { get => Get(true); set => Set(value); }
    public bool ShowInTray { get => Get(true); set => Set(value); }
    public bool LowLatency { get => Get(true); set => Set(value); }
    public bool MuteMac { get => Get(true); set => Set(value); }
    public bool AutoUpdate { get => Get(true); set => Set(value); }
    public string Sidebar { get => Get("link"); set => Set(value); }
    public bool Onboarded { get => Get(false); set => Set(value); }
    public string SettingsSection { get => Get("general"); set => Set(value); }

    private T Get<T>(T fallback, [CallerMemberName] string key = "") => Store.Get(key, fallback);

    private void Set<T>(T value, [CallerMemberName] string key = "")
    {
        if (Store.Has(key) && Equals(Store.Get(key, value), value)) return;
        Store.Set(key, value);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(key));
    }
}
