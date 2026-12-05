namespace DualLink;

/// <summary>
/// Appends to logs\duallink.log next to the exe (falls back to %AppData%\DualLink\logs).
/// Keeps troubleshooting possible without copying text out of the Status window.
/// </summary>
internal static class FileLog
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly Lock Gate = new();
    private static string? path;

    public static string Path => path ??= Choose();

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(Path);
                if (file.Exists && file.Length > MaxBytes) File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, line);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Choose()
    {
        foreach (var dir in new[]
                 {
                     System.IO.Path.Combine(AppContext.BaseDirectory, "logs"),
                     System.IO.Path.Combine(Paths.Folder, "logs"),
                 })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var candidate = System.IO.Path.Combine(dir, "duallink.log");
                File.AppendAllText(candidate, "");
                return candidate;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "duallink.log");
    }
}
