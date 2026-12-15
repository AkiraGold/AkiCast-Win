namespace AkiCastWin;

internal static class AppLog
{
    private static readonly string DirPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AkiCast");
    private static readonly string LogPath = Path.Combine(DirPath, "debug.log");
    private static readonly object Gate = new();

    public static readonly bool Enabled = File.Exists(Path.Combine(DirPath, "debug.enabled"));

    public static void Write(string message)
    {
        if (!Enabled) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirPath);
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}\n");
            }
        }
        catch
        {
            // Logging must never break audio paths.
        }
    }
}
