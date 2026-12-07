using System.Buffers;
using System.Text.Json;
using Flu.SmtpForM365.Configuration;

namespace Flu.SmtpForM365.Queue;

public enum QueueState { Pending, Failed }

public enum QueueActionResult { Done, NotFound, Busy }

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
    public const string NotificationOrigin = "notification";
    /// <summary>Stand des Entwurfs beim Versand großer Mails, damit Wiederholungen nicht doppelt zustellen.</summary>
    public DraftProgress? Draft { get; init; }
    /// <summary>
    /// Beim Empfang vergebene Message-ID, falls die Mail keine hatte. Jeder Versuch nutzt dieselbe,
    /// damit Exchange eine doppelt angekommene Mail erkennen kann. Fehlt bei älteren Einträgen.
    /// </summary>
    public string? MessageId { get; init; }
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
    private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
    private readonly HashSet<string> _delivering = new(StringComparer.Ordinal);

    /// <summary>Mails, deren Begleitdatei beim Start nicht lesbar war. Sie bleiben liegen und erscheinen nicht in der Warteschlange.</summary>
    public int UnreadableCount => _unreadable.Count;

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

    public Task<QueueEntry> EnqueueAsync(ReadOnlyMemory<byte> message, QueueEntry entry, CancellationToken ct) =>
        EnqueueAsync(new ReadOnlySequence<byte>(message), entry, ct);

    /// <summary>Nimmt den SMTP-Puffer direkt entgegen, ohne ihn vorher in ein Array zu kopieren.</summary>
    public async Task<QueueEntry> EnqueueAsync(ReadOnlySequence<byte> message, QueueEntry entry, CancellationToken ct)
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
            foreach (var segment in message) await fs.WriteAsync(segment, ct);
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

    /// <summary>
    /// Fällige Mails für die Zustellung übernehmen. Bis <see cref="EndDelivery"/> gelten sie als „wird zugestellt“:
    /// Kein zweiter Worker greift sie, Löschen und Erneut senden werden abgelehnt.
    /// </summary>
    /// <param name="allowLarge">false: keine große Mail übernehmen; true: höchstens eine.</param>
    public IReadOnlyList<QueueEntry> ClaimDue(DateTimeOffset now, int max, bool allowLarge = true)
    {
        lock (_lock)
        {
            var due = new List<QueueEntry>();
            var candidates = _entries.Values
                .Where(e => e.State == QueueState.Pending && e.NextAttemptAt <= now && !_delivering.Contains(e.Id))
                .OrderBy(e => e.NextAttemptAt);
            foreach (var e in candidates)
            {
                if (due.Count >= max) break;
                if (IsLarge(e))
                {
                    if (!allowLarge) continue;
                    allowLarge = false;
                }
                due.Add(e);
            }
            foreach (var e in due) _delivering.Add(e.Id);
            return due;
        }
    }

    /// <summary>Große Mails gehen über einen Entwurf und belegen beim Versand viel Speicher.</summary>
    public static bool IsLarge(QueueEntry e) => e.Size > RelayLimits.DirectSendMaxBytes;

    public void EndDelivery(string id)
    {
        lock (_lock) _delivering.Remove(id);
    }

    public bool IsDelivering(string id)
    {
        lock (_lock) return _delivering.Contains(id);
    }

    public (int Pending, int Failed) Counts()
    {
        lock (_lock)
            return (_entries.Values.Count(e => e.State == QueueState.Pending),
                    _entries.Values.Count(e => e.State == QueueState.Failed));
    }

    /// <summary>
    /// Übernimmt den neuen Stand und schreibt ihn in die Begleitdatei. Der Stand im Speicher gilt auch dann,
    /// wenn das Schreiben scheitert (Platte voll): Versuchszähler und Wartezeit bleiben so richtig.
    /// </summary>
    public void Update(QueueEntry entry)
    {
        lock (_lock)
        {
            if (!_entries.ContainsKey(entry.Id)) return;
            _entries[entry.Id] = entry;
            WriteMeta(entry.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, entry);
        }
    }

    /// <summary>Verschiebt den nächsten Versuch nur im Speicher, wenn die Begleitdatei gerade nicht geschrieben werden kann.</summary>
    public void Defer(string id, DateTimeOffset nextAttempt)
    {
        lock (_lock)
            if (_entries.TryGetValue(id, out var e) && e.State == QueueState.Pending)
                _entries[id] = e with { NextAttemptAt = nextAttempt };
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
            // Den Entwurf räumt der Worker auf. Ohne Verweis darauf beginnt „Erneut senden“ sauber von vorn,
            // statt einen gelöschten Entwurf für gesendet zu halten.
            var failed = e with { State = QueueState.Failed, LastError = error, FailedAt = DateTimeOffset.UtcNow, Draft = null };
            var source = Path.Combine(_paths.QueueDirectory, id + ".eml");
            if (!File.Exists(source))
            {
                // Ohne Mail-Datei gibt es nichts aufzubewahren. Den Auftrag entfernen, statt ihn endlos erneut zu versuchen.
                _logger.LogError("Mail {Id}: Die Mail-Datei fehlt, der Auftrag wird aus der Warteschlange entfernt.", id);
                TryDelete(Path.Combine(_paths.QueueDirectory, id + ".json"));
                _entries.Remove(id);
                return failed;
            }

            // Reihenfolge so, dass ein Absturz an jeder Stelle die Mail erhält: neue Begleitdatei, Mail, alte Begleitdatei.
            WriteMeta(_paths.FailedDirectory, failed);
            try
            {
                File.Move(source, Path.Combine(_paths.FailedDirectory, id + ".eml"), overwrite: true);
            }
            catch
            {
                TryDelete(Path.Combine(_paths.FailedDirectory, id + ".json"));
                throw;
            }
            TryDelete(Path.Combine(_paths.QueueDirectory, id + ".json"));
            _entries[id] = failed;
            return failed;
        }
    }

    public QueueActionResult Retry(string id)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e)) return QueueActionResult.NotFound;
            if (_delivering.Contains(id)) return QueueActionResult.Busy;
            var pending = e with
            {
                State = QueueState.Pending,
                Attempts = 0,
                NextAttemptAt = DateTimeOffset.UtcNow,
                FailedAt = null,
                ReceivedAt = e.State == QueueState.Failed ? DateTimeOffset.UtcNow : e.ReceivedAt,
            };
            // Wie bei MarkFailed: erst die neue Begleitdatei, dann die Mail, zuletzt die alte Begleitdatei.
            WriteMeta(_paths.QueueDirectory, pending);
            if (e.State == QueueState.Failed)
            {
                try
                {
                    File.Move(Path.Combine(_paths.FailedDirectory, id + ".eml"), Path.Combine(_paths.QueueDirectory, id + ".eml"), overwrite: true);
                }
                catch
                {
                    TryDelete(Path.Combine(_paths.QueueDirectory, id + ".json"));
                    throw;
                }
                TryDelete(Path.Combine(_paths.FailedDirectory, id + ".json"));
            }
            _entries[id] = pending;
        }
        _signal.Release();
        return QueueActionResult.Done;
    }

    /// <param name="removed">Der gelöschte Eintrag, z. B. um einen begonnenen Entwurf aufzuräumen.</param>
    public QueueActionResult Delete(string id, out QueueEntry? removed)
    {
        removed = null;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e)) return QueueActionResult.NotFound;
            // Während der Zustellung ist die Mail-Datei offen und die Mail evtl. schon bei Microsoft 365.
            if (_delivering.Contains(id)) return QueueActionResult.Busy;
            _entries.Remove(id);
            DeleteFiles(e.State == QueueState.Pending ? _paths.QueueDirectory : _paths.FailedDirectory, id);
            removed = e;
            return QueueActionResult.Done;
        }
    }

    public int PurgeFailedOlderThan(TimeSpan age)
    {
        var cutoff = DateTimeOffset.UtcNow - age;
        List<string> ids;
        lock (_lock)
            ids = _entries.Values.Where(e => e.State == QueueState.Failed && (e.FailedAt ?? e.ReceivedAt) < cutoff).Select(e => e.Id).ToList();
        return ids.Count(id => Delete(id, out _) == QueueActionResult.Done);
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
                // Mail nicht anfassen: Die Datei kann nur vorübergehend gesperrt sein (Virenscanner, Sicherung).
                _unreadable.Add(id);
                _logger.LogError(ex, "Begleitdatei {File} ist nicht lesbar. Die Mail bleibt liegen und wird beim nächsten Start erneut gelesen.", json);
            }
        }
    }

    private void CleanupOrphans(string dir)
    {
        foreach (var tmp in Directory.EnumerateFiles(dir, "*.tmp")) TryDelete(tmp);
        foreach (var eml in Directory.EnumerateFiles(dir, "*.eml"))
        {
            var id = Path.GetFileNameWithoutExtension(eml);
            if (!_entries.ContainsKey(id) && !_unreadable.Contains(id))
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
