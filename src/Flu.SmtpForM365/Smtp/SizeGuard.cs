using System.IO.Pipelines;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using SmtpServer.IO;
using SmtpServer.Protocol;

namespace Flu.SmtpForM365.Smtp;

/// <summary>
/// Setzt die Größengrenze durch, bevor SmtpServer die Daten sieht.
/// <para>
/// SmtpServer 11.1 prüft die Grenze erst nach dem Lesen und sucht danach das Endezeichen „.“. Kommt beides im selben
/// Lesevorgang an (Mail nur knapp zu groß), verwirft die Bibliothek ihren eigenen Fehler, wartet auf weitere Daten und
/// antwortet nicht. Das Gerät wartet dann bis zum Ablauf der Sitzung (10 Minuten).
/// </para>
/// <para>
/// Dieser Leser gibt der Bibliothek nie mehr ungelesene Daten als erlaubt. Wird die Grenze überschritten, meldet er sofort
/// „552“ und beendet die Sitzung, egal ob das Endezeichen schon da ist. Die Antwort schreibt SmtpServer selbst, so wie
/// bei jeder anderen Abweisung.
/// </para>
/// </summary>
internal sealed class SizeGuardPipe(ISecurableDuplexPipe inner, long maxBytes) : ISecurableDuplexPipe
{
    private PipeReader? _guardedFor;
    private SizeGuardReader? _guard;

    public PipeReader Input
    {
        get
        {
            // Nach STARTTLS liefert die Bibliothek einen neuen Leser über die verschlüsselte Verbindung.
            var current = inner.Input;
            if (!ReferenceEquals(current, _guardedFor))
            {
                _guardedFor = current;
                _guard = new SizeGuardReader(current, maxBytes);
            }
            return _guard!;
        }
    }

    public PipeWriter Output => inner.Output;
    public bool IsSecure => inner.IsSecure;
    public SslProtocols SslProtocol => inner.SslProtocol;

    public Task UpgradeAsync(X509Certificate certificate, SslProtocols protocols, CancellationToken cancellationToken = default) =>
        inner.UpgradeAsync(certificate, protocols, cancellationToken);

    public void Dispose() => inner.Dispose();

    internal static SmtpResponseException TooLarge(long maxBytes) =>
        new(new SmtpResponse(SmtpReplyCode.SizeLimitExceeded, $"5.3.4 Nachricht zu groß (höchstens {maxBytes / 1024 / 1024.0:0.#} MB)"), true);
}

internal sealed class SizeGuardReader(PipeReader inner, long maxBytes) : PipeReader
{
    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
        Check(await inner.ReadAsync(cancellationToken).ConfigureAwait(false));

    public override bool TryRead(out ReadResult result)
    {
        if (!inner.TryRead(out result)) return false;
        result = Check(result);
        return true;
    }

    private ReadResult Check(ReadResult result)
    {
        if (result.Buffer.Length <= maxBytes) return result;
        // Nichts als gelesen markieren: Der nächste Leseversuch bekommt sofort dieselben Daten und landet wieder hier,
        // statt auf neue Daten zu warten. So beendet SmtpServer die Sitzung mit „552“, auch wenn es die erste Ausnahme verwirft.
        inner.AdvanceTo(result.Buffer.Start);
        throw SizeGuardPipe.TooLarge(maxBytes);
    }

    public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);
    public override void CancelPendingRead() => inner.CancelPendingRead();
    public override void Complete(Exception? exception = null) => inner.Complete(exception);
    public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
}
