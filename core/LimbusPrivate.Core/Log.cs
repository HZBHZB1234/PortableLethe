using System.Text;

namespace LimbusPrivate.Core;

/// <summary>
/// Minimal logger that writes both to the BepInEx console (via <see cref="Sink"/>)
/// and to LimbusPrivate/logs/boot.log. The console sink is wired up by the patcher.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _file;

    public static Action<string>? Sink;

    public static void Initialize(string logFile)
    {
        _file = logFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            File.AppendAllText(logFile, $"\r\n===== {DateTime.Now:u} LimbusPrivate core =====\r\n", Encoding.UTF8);
        }
        catch { /* logging must never throw */ }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    public static void Error(string message, Exception ex) =>
        Write("ERROR", $"{message}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] [{level,-5}] {message}";
        try { Sink?.Invoke(line); } catch { }
        if (_file is null) return;
        lock (Gate)
        {
            try { File.AppendAllText(_file, line + "\r\n", Encoding.UTF8); } catch { }
        }
    }
}
