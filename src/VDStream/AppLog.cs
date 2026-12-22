using System.Text;

namespace VDStream;

/// <summary>Small in-memory ring buffer of application events, also mirrored to the console.</summary>
public sealed class AppLog
{
    private readonly object _sync = new();
    private readonly LinkedList<LogEntryDto> _entries = new();
    private const int Capacity = 200;

    public void Info(string message) => Add("info", message);
    public void Warn(string message) => Add("warn", message);
    public void Error(string message) => Add("error", message);

    public void Add(string level, string message)
    {
        var entry = new LogEntryDto
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Level = level,
            Message = message,
        };
        lock (_sync)
        {
            _entries.AddLast(entry);
            while (_entries.Count > Capacity) _entries.RemoveFirst();
        }

        var tag = level switch { "warn" => "WARN", "error" => "ERR ", _ => "INFO" };
        try
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{tag}] {message}");
        }
        catch
        {
            // Console may be unavailable when hosted as a service.
        }
    }

    public List<LogEntryDto> Snapshot(int max = 80)
    {
        lock (_sync)
        {
            var count = Math.Min(max, _entries.Count);
            return _entries.Skip(_entries.Count - count).ToList();
        }
    }

    public static void TrySetUtf8Console()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Ignore: redirected or legacy console.
        }
    }
}
