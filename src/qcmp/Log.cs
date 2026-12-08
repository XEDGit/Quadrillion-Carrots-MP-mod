using System.Text;

namespace Qcmp;

internal static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _writer;

    public static void Init(string dir, string tag)
    {
        var logDir = Environment.GetEnvironmentVariable("QCMP_LOG_DIR");
        if (string.IsNullOrEmpty(logDir)) logDir = Path.Combine(dir, "logs");
        try { Directory.CreateDirectory(logDir); }
        catch (Exception) { logDir = Path.Combine(Path.GetTempPath(), "QCMP", "logs"); Directory.CreateDirectory(logDir); }
        // One file per game start: keep the newest few.
        try
        {
            foreach (var old in new DirectoryInfo(logDir).GetFiles("qcmp-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(29))
                old.Delete();
        }
        catch (Exception) { }
        var path = Path.Combine(logDir, $"qcmp-{tag}-{Environment.ProcessId}.log");
        _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
        {
            AutoFlush = true
        };
        Info($"log started: {path}");
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);
    public static void Error(string msg, Exception e) => Write("ERR ", $"{msg}: {e}");

    private static void Write(string level, string msg)
    {
        lock (Gate)
        {
            _writer?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{level}] [t{Environment.CurrentManagedThreadId}] {msg}");
        }
    }
}
