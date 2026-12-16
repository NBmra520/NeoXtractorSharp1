namespace NeoXtractor.Core.Infrastructure;

/// <summary>Log severity levels, mirroring core/logger.py.</summary>
public enum LogLevel
{
    Debug = 10,
    Info = 20,
    Warning = 30,
    Error = 40,
    Critical = 50,
}

/// <summary>
/// Minimal logging facade used across the kernel (replacement of core/logger.py).
/// A console sink is installed by default; the GUI may install additional sinks.
/// </summary>
public static class Log
{
    private static readonly Lock Gate = new();
    private static volatile LogLevel _minimumLevel = LogLevel.Info;
    private static readonly List<Action<string>> Sinks = [];

    public static event Action<string>? MessageEmitted
    {
        add
        {
            lock (Gate)
            {
                Sinks.Add(value!);
            }
        }
        remove
        {
            lock (Gate)
            {
                Sinks.Remove(value!);
            }
        }
    }

    public static LogLevel MinimumLevel
    {
        get
        {
            lock (Gate)
            {
                return _minimumLevel;
            }
        }
        set
        {
            lock (Gate)
            {
                _minimumLevel = value;
            }
        }
    }

    internal static bool IsDebugEnabled => _minimumLevel <= LogLevel.Debug;

    public static void Debug(string message) => Write(LogLevel.Debug, "DEBUG", message);

    public static void Info(string message) => Write(LogLevel.Info, "INFO", message);

    public static void Warning(string message) => Write(LogLevel.Warning, "WARNING", message);

    public static void Error(string message) => Write(LogLevel.Error, "ERROR", message);

    public static void Critical(string message) => Write(LogLevel.Critical, "CRITICAL", message);

    private static void Write(LogLevel level, string label, string message)
    {
        List<Action<string>> sinks;
        lock (Gate)
        {
            if (level < _minimumLevel)
            {
                return;
            }
            sinks = [.. Sinks];
        }

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} - {label} - NeoXtractor - {message}";
        if (sinks.Count == 0)
        {
            Console.WriteLine(line);
            return;
        }

        foreach (var sink in sinks)
        {
            sink(line);
        }
    }
}
