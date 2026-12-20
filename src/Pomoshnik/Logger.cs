using System.Text;

namespace Pomoshnik;

/// <summary>Plain daily log file in %LOCALAPPDATA%\Pomoshnik\logs. Never pass the API key here.</summary>
static class Logger
{
    static readonly object Gate = new();

    static Logger()
    {
        _ = Task.Run(CleanupOldLogs);
    }

    public static void Info(string message) => Write("INFO ", message);
    public static void Warn(string message) => Write("WARN ", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Conversation transcript lines (what the user said, what the assistant said): full text goes to a short-lived
    /// transcripts-YYYY-MM-DD.log (3-day retention), while the main daily log records only a privacy-safe summary.
    /// </summary>
    public static void Transcript(string who, string text)
    {
        Write("TALK ", $"{who}: [{text.Length} chars]");
        WriteToFile("transcripts-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log", "TALK ", $"{who}: {text}");
    }

    static void Write(string level, string message) =>
        WriteToFile(DateTime.Now.ToString("yyyy-MM-dd") + ".log", level, message);

    static void WriteToFile(string fileName, string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                var file = Path.Combine(AppPaths.LogsDir, fileName);
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {level} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break the app.
        }
    }

    static void CleanupOldLogs()
    {
        try
        {
            var dir = AppPaths.LogsDir;
            if (!Directory.Exists(dir)) return;
            var now = DateTime.UtcNow;
            var mainCutoff = now - TimeSpan.FromDays(14);
            var transcriptCutoff = now - TimeSpan.FromDays(3);
            foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    var cutoff = name.StartsWith("transcripts-", StringComparison.OrdinalIgnoreCase)
                        ? transcriptCutoff
                        : mainCutoff;
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // Skip locked or inaccessible log files.
                }
            }
        }
        catch
        {
            // Cleanup must never break the app.
        }
    }
}
