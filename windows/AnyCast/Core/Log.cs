namespace AnyCast;

static class Paths
{
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnyCast");
    public static readonly string Logs = Path.Combine(Data, "Logs");
    public static readonly string Bin = Path.Combine(Data, "bin");
    public static readonly string Log = Path.Combine(Logs, "AnyCast.log");
    public static readonly string FFmpegLog = Path.Combine(Logs, "AnyCast-ffmpeg.log");

    static Paths() => Directory.CreateDirectory(Logs);
}

static class Log
{
    private static readonly object Gate = new();

    public static void Rotate()
    {
        foreach (var path in new[] { Paths.Log, Paths.FFmpegLog })
        {
            if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.WriteAllText(path, "");
        }
    }

    public static void Write(string message)
    {
        var line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {message}{Environment.NewLine}";
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (Gate)
            {
                try { File.AppendAllText(Paths.Log, line); } catch (IOException) { }
            }
        });
    }

    public static Stream FFmpegStream() =>
        new FileStream(Paths.FFmpegLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
}
