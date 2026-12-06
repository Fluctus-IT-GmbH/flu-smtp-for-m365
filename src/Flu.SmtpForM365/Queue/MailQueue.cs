using System.Text.Json;
using Flu.SmtpForM365.Configuration;

namespace Flu.SmtpForM365.Queue;

public enum QueueState { Pending, Failed }

/// <summary>Begleitdaten einer Mail in der Warteschlange (liegt als .json neben der .eml).</summary>
public sealed record QueueEntry
{
    public string Id { get; init; } = "";
    public DateTimeOffset ReceivedAt { get; init; }
    public string RemoteIp { get; init; } = "";
    public string EnvelopeFrom { get; init; } = "";
    public List<string> Recipients { get; init; } = [];
    public long Size { get; init; }
    public string Subject { get; init; } = "";
    public string HeaderFrom { get; init; } = "";
    public QueueState State { get; init; } = QueueState.Pending;
    public int Attempts { get; init; }
    public DateTimeOffset NextAttemptAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? FailedAt { get; init; }
    /// <summary>Kennzeichnet interne Mails (Testmail, Benachrichtigung), die nicht über SMTP kamen.</summary>
    public string Origin { get; init; } = "smtp";
    /// <summary>Stand des Entwurfs beim Versand großer Mails, damit Wiederholungen nicht doppelt zustellen.</summary>
    public DraftProgress? Draft { get; init; }
}

public sealed record DraftProgress
{
    public string Mailbox { get; init; } = "";
    public string DraftId { get; init; } = "";
    public List<int> UploadedAttachments { get; init; } = [];
    public bool SendRequested { get; init; }

    /// <summary>Der Entwurf trägt das Versandpostfach als Absender („Absender umschreiben“).</summary>
    public bool Rewritten { get; init; }
}

/// <summary>
/// Dateibasierte Warteschlange. Eine Mail gilt erst als angenommen, wenn .eml und .json
/// vollständig auf der Platte liegen. Erst dann bekommt der Client „250 OK“.
/// </summary>
public sealed class MailQueue
{
    private readonly AppPaths _paths;
    private readonly ILogger<MailQueue> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, QueueEntry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0);

    public MailQueue(AppPaths paths, ILogger<MailQueue> logger)
    {
        _paths = paths;
        _logger = logger;
        LoadFrom(_paths.QueueDirectory, QueueState.Pending);
        LoadFrom(_paths.FailedDirectory, QueueState.Failed);
        CleanupOrphans(_paths.QueueDirectory);
    }

    public string MessagePath(QueueEntry e) =>
        Path.Combine(e.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, e.Id + ".eml");

    public async Task<QueueEntry> EnqueueAsync(ReadOnlyMemory<byte> message, QueueEntry entry, CancellationToken ct)
    {
        var id = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        entry = entry with
        {
            Id = id,
            State = QueueState.Pending,
            Size = message.Length,
            NextAttemptAt = DateTimeOffset.UtcNow,
        };
        var emlPath = Path.Combine(_paths.QueueDirectory, id + ".eml");
        var tmpEml = emlPath + ".tmp";
        await using (var fs = new FileStream(tmpEml, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            await fs.WriteAsync(message, ct);
            await fs.FlushAsync(ct);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmpEml, emlPath);
        WriteMeta(_paths.QueueDirectory, entry);

        lock (_lock) _entries[id] = entry;
        _signal.Release();
        return entry;
    }

    public async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { await _signal.WaitAsync(timeout, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    public IReadOnlyList<QueueEntry> Snapshot()
    {
        lock (_lock) return _entries.Values.OrderBy(e => e.ReceivedAt).ToList();
    }

    public QueueEntry? Get(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id);
    }

    public IReadOnlyList<QueueEntry> Due(DateTimeOffset now, ISet<string> exclude)
    {
        lock (_lock)
            return _entries.Values
                .Where(e => e.State == QueueState.Pending && e.NextAttemptAt <= now && !exclude.Contains(e.Id))
                .OrderBy(e => e.NextAttemptAt)
                .ToList();
    }

    public (int Pending, int Failed) Counts()
    {
        lock (_lock)
            return (_entries.Values.Count(e => e.State == QueueState.Pending),
                    _entries.Values.Count(e => e.State == QueueState.Failed));
    }

    public void Update(QueueEntry entry)
    {
        lock (_lock)
        {
            if (!_entries.ContainsKey(entry.Id)) return;
            WriteMeta(entry.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, entry);
            _entries[entry.Id] = entry;
        }
    }

    public void Complete(string id)
    {
        lock (_lock)
        {
            if (!_entries.Remove(id, out var e)) return;
            DeleteFiles(e.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, id);
        }
    }

    public QueueEntry? MarkFailed(string id, string error)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e) || e.State == QueueState.Failed) return null;
            var failed = e with { State = QueueState.Failed, LastError = error, FailedAt = DateTimeOffset.UtcNow };
            File.Move(Path.Combine(_paths.QueueDirectory, id + ".eml"), Path.Combine(_paths.FailedDirectory, id + ".eml"), overwrite: true);
            WriteMeta(_paths.FailedDirectory, failed);
            TryDelete(Path.Combine(_paths.QueueDirectory, id + ".json"));
            _entries[id] = failed;
            return failed;
        }
    }

    public bool Retry(string id)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e)) return false;
            var pending = e with
            {
                State = QueueState.Pending,
                Attempts = 0,
                NextAttemptAt = DateTimeOffset.UtcNow,
                FailedAt = null,
                ReceivedAt = e.State == QueueState.Failed ? DateTimeOffset.UtcNow : e.ReceivedAt,
            };
            if (e.State == QueueState.Failed)
            {
                File.Move(Path.Combine(_paths.FailedDirectory, id + ".eml"), Path.Combine(_paths.QueueDirectory, id + ".eml"), overwrite: true);
                TryDelete(Path.Combine(_paths.FailedDirectory, id + ".json"));
            }
            WriteMeta(_paths.QueueDirectory, pending);
            _entries[id] = pending;
        }
        _signal.Release();
        return true;
    }

    public bool Delete(string id)
    {
        lock (_lock)
        {
            if (!_entries.Remove(id, out var e)) return false;
            DeleteFiles(e.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, id);
            return true;
        }
    }

    public int PurgeFailedOlderThan(TimeSpan age)
    {
        var cutoff = DateTimeOffset.UtcNow - age;
        List<string> ids;
        lock (_lock)
            ids = _entries.Values.Where(e => e.State == QueueState.Failed && (e.FailedAt ?? e.ReceivedAt) < cutoff).Select(e => e.Id).ToList();
        foreach (var id in ids) Delete(id);
        return ids.Count;
    }

    private void LoadFrom(string dir, QueueState state)
    {
        foreach (var json in Directory.EnumerateFiles(dir, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(json);
            try
            {
                if (!File.Exists(Path.Combine(dir, id + ".eml")))
                {
                    _logger.LogWarning("Begleitdatei ohne Mail gefunden und entfernt: {File}", json);
                    TryDelete(json);
                    continue;
                }
                var e = JsonSerializer.Deserialize<QueueEntry>(File.ReadAllText(json), SettingsStore.JsonOptions);
                if (e is null || e.Id != id) throw new InvalidDataException("Ungültige Begleitdatei.");
                _entries[id] = e with { State = state };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Begleitdatei {File} ist beschädigt und wird übersprungen.", json);
            }
        }
    }

    private void CleanupOrphans(string dir)
    {
        foreach (var tmp in Directory.EnumerateFiles(dir, "*.tmp")) TryDelete(tmp);
        foreach (var eml in Directory.EnumerateFiles(dir, "*.eml"))
        {
            var id = Path.GetFileNameWithoutExtension(eml);
            if (!_entries.ContainsKey(id))
            {
                // Mail ohne Begleitdatei: Der Client hat dafür nie ein OK bekommen und sendet erneut.
                _logger.LogWarning("Unvollständig angenommene Mail verworfen: {File}", eml);
                TryDelete(eml);
            }
        }
    }

    private static void WriteMeta(string dir, QueueEntry e)
    {
        var path = Path.Combine(dir, e.Id + ".json");
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, e, SettingsStore.JsonOptions);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void DeleteFiles(string dir, string id)
    {
        TryDelete(Path.Combine(dir, id + ".json"));
        TryDelete(Path.Combine(dir, id + ".eml"));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
