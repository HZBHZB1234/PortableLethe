using System.Text;

namespace PortableLethe.Core;

/// <summary>Severity of one line; the console sink routes by this instead of by the text.</summary>
public enum LogLevel
{
    Info,
    Warn,
    Error,
}

/// <summary>
/// Minimal logger that writes both to the BepInEx console (via <see cref="Sink"/>) and to
/// PortableLethe/logs/boot.log. The console sink is wired up by the patcher.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _file;

    /// <summary>
    /// Receives the level and the already formatted line. The level is passed separately because
    /// a consumer that sniffs the text ("[ERROR]" in a message body) promotes the wrong lines.
    /// </summary>
    public static Action<LogLevel, string>? Sink;

    public static void Initialize(string logFile)
    {
        _file = logFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            File.AppendAllText(logFile, $"\r\n===== {DateTime.Now:u} PortableLethe core =====\r\n", Encoding.UTF8);
        }
        catch { /* logging must never throw */ }
    }

    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    public static void Error(string message, Exception ex) =>
        Write(LogLevel.Error, $"{message}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(LogLevel level, string message)
    {
        var tag = level switch
        {
            LogLevel.Info => "INFO",
            LogLevel.Warn => "WARN",
            _ => "ERROR",
        };
        var line = $"[{DateTime.Now:HH:mm:ss}] [{tag,-5}] {message}";
        try { Sink?.Invoke(level, line); } catch { }
        if (_file is null) return;
        lock (Gate)
        {
            try { File.AppendAllText(_file, line + "\r\n", Encoding.UTF8); } catch { }
        }
    }
}
