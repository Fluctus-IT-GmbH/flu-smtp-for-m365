using System.Text;
using System.Threading.Channels;

namespace Flu.SmtpForM365.Logging;

public sealed record LogEntry(long Seq, DateTimeOffset Time, string Level, string Category, string Message);

/// <summary>
/// Schreibt das Protokoll in Tagesdateien (logs\relay-JJJJMMTT.log) und hält die letzten
/// Einträge für die Oberfläche im Speicher. Steuerzeichen werden vorher entfernt.
/// </summary>
public sealed class RelayLog : ILoggerProvider
{
    private const int BufferSize = 2000;
    private readonly string _dir;
    private readonly LogEntry[] _ring = new LogEntry[BufferSize];
    private readonly Lock _lock = new();
    private readonly Channel<LogEntry> _channel = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writer;
    private long _seq;

    public RelayLog(string logDirectory)
    {
        _dir = logDirectory;
        Directory.CreateDirectory(_dir);
        _writer = Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, ShortCategory(categoryName), categoryName.StartsWith("Microsoft.", StringComparison.Ordinal) || categoryName.StartsWith("System.", StringComparison.Ordinal));

    public IReadOnlyList<LogEntry> Since(long seq, int max = 500)
    {
        lock (_lock)
        {
            var first = Math.Max(Math.Max(seq + 1, _seq - BufferSize + 1), 1);
            if (_seq - first + 1 > max) first = _seq - max + 1;
            var result = new List<LogEntry>();
            for (var s = first; s <= _seq; s++) result.Add(_ring[s % BufferSize]);
            return result;
        }
    }

    private void Add(LogLevel level, string category, string message)
    {
        LogEntry entry;
        lock (_lock)
        {
            _seq++;
            entry = new LogEntry(_seq, DateTimeOffset.Now, LevelName(level), category, Clean(message));
            _ring[_seq % BufferSize] = entry;
        }
        _channel.Writer.TryWrite(entry);
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<LogEntry>();
        var sb = new StringBuilder();
        while (await _channel.Reader.WaitToReadAsync())
        {
            batch.Clear();
            while (batch.Count < 500 && _channel.Reader.TryRead(out var e)) batch.Add(e);
            foreach (var day in batch.GroupBy(e => e.Time.Date))
            {
                sb.Clear();
                foreach (var e in day) Append(sb, e);
                try
                {
                    await File.AppendAllTextAsync(Path.Combine(_dir, $"relay-{day.Key:yyyyMMdd}.log"), sb.ToString(), Encoding.UTF8);
                }
                catch (IOException) { /* Protokoll darf den Dienst nie stören */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void Append(StringBuilder sb, LogEntry e) =>
        sb.Append(e.Time.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(e.Level.PadRight(7))
          .Append(' ').Append(e.Category).Append(": ").AppendLine(e.Message);

    internal static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c is '\n' or '\t' || !char.IsControl(c) ? c : ' ');
        return sb.ToString();
    }

    private static string LevelName(LogLevel l) => l switch
    {
        LogLevel.Critical => "KRITISCH",
        LogLevel.Error => "FEHLER",
        LogLevel.Warning => "WARNUNG",
        LogLevel.Information => "INFO",
        _ => "DEBUG",
    };

    private static string ShortCategory(string c)
    {
        var i = c.LastIndexOf('.');
        return i >= 0 ? c[(i + 1)..] : c;
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(3));
    }

    private sealed class Logger(RelayLog owner, string category, bool framework) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= (framework ? LogLevel.Warning : LogLevel.Information);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, exception);
            if (exception is not null) msg += " | " + exception.GetType().Name + ": " + exception.Message;
            owner.Add(logLevel, category, msg);
        }
    }
}
