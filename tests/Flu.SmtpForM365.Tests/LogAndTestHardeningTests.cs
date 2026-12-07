using System.Text;
using Flu.SmtpForM365.Logging;
using Microsoft.Extensions.Logging;

namespace Flu.SmtpForM365.Tests;

/// <summary>Protokoll: Werte aus SMTP-Daten oder Fehlertexten dürfen keine eigenen Protokollzeilen erzeugen.</summary>
public class LogInjectionTests
{
    private const string Forged = "2026-01-01 00:00:00.000 INFO    Fake: gefälschte Zeile";
    private const char LineSeparator = (char)0x2028;

    private static bool IsLineBreak(char c) => c is '\r' or '\n' or (char)0x85 or (char)0x2028 or (char)0x2029;

    [Theory]
    [InlineData("a\nb", "a\\nb")]
    [InlineData("a\r\nb", "a\\r\\nb")]
    [InlineData("a\rb", "a\\rb")]
    [InlineData("a\u000Bb\u000Cc\u0000d\u001Be", "a b c d e")]
    [InlineData("a\tb ä €", "a\tb ä €")]
    public void CleanKeepsTextOnOneLine(string input, string expected) =>
        Assert.Equal(expected, RelayLog.Clean(input));

    [Theory]
    [InlineData(0x85, "a\\u0085b")]
    [InlineData(0x2028, "a\\u2028b")]
    [InlineData(0x2029, "a\\u2029b")]
    public void CleanEscapesUnicodeLineBreaks(int codePoint, string expected) =>
        Assert.Equal(expected, RelayLog.Clean("a" + (char)codePoint + "b"));

    // Konfigurationsfehler enthalten Werte aus config.json (CodeQL cs/log-forging).
    [Theory]
    [InlineData("a\r\nb", "a\\r\\nb")]
    [InlineData("a\u0085b\u2028c\u2029d", "a\\u0085b\\u2028c\\u2029d")]
    [InlineData("a\tb ä", "a\tb ä")]
    public void ConfigErrorsAreLoggedOnOneLine(string input, string expected)
    {
        var result = Flu.SmtpForM365.Configuration.SettingsStore.OneLine(input);
        Assert.Equal(expected, result);
        Assert.DoesNotContain(result, IsLineBreak);
    }

    [Fact]
    public void LineBreaksInValuesAndExceptionsDoNotForgeEntries()
    {
        var dir = Directory.CreateTempSubdirectory("relaylog-").FullName;
        try
        {
            var log = new RelayLog(dir);
            using (var factory = new LoggerFactory([log]))
            {
                var logger = factory.CreateLogger("Flu.SmtpForM365.Smtp.SmtpHostedService");
                logger.LogWarning("Absender {From} ist nicht erlaubt.", $"\"scan\n{Forged}\"@firma.de");
                logger.LogError(new InvalidOperationException($"Erste Zeile\r\n{Forged}{LineSeparator}{Forged}"), "Fehler beim Senden.");
            }
            log.Dispose();   // schreibt die Datei

            var entries = log.Since(0);
            Assert.Equal(2, entries.Count);
            Assert.All(entries, e => Assert.DoesNotContain(e.Message, IsLineBreak));
            Assert.Contains("\\n" + Forged, entries[0].Message);

            var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(dir, "relay-*.log")), Encoding.UTF8);
            Assert.Equal(2, lines.Length);
            Assert.Contains("WARNUNG SmtpHostedService: Absender \"scan\\n2026-01-01", lines[0]);
            Assert.Contains("FEHLER  SmtpHostedService: Fehler beim Senden. | InvalidOperationException: Erste Zeile\\r\\n2026-01-01", lines[1]);
            Assert.Contains("\\u20282026-01-01", lines[1]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// Szenario aus dem Prüfbericht (N6): Der SMTP-Server macht aus der Maskierung \n im zitierten
    /// Absender ein echtes LF. Abgewiesener Absender (andere.de) und angenommener (firma.de).
    /// </summary>
    [Theory]
    [InlineData("andere.de")]
    [InlineData("firma.de")]
    public async Task SenderFromSmtpCannotForgeLogLines(string domain)
    {
        var sender = "\"scan\\n" + Forged + "\"@" + domain;
        var dir = Directory.CreateTempSubdirectory("relaylog-").FullName;
        try
        {
            var log = new RelayLog(dir);
            var raw = new CapturingLoggerProvider();
            using (var factory = new LoggerFactory([log, raw]))
            await using (var h = new RelayHarness(logs: factory))
            {
                await h.StartAsync();
                var (smtp, greeting) = await RawSmtp.ConnectAsync(h.Port);
                using (smtp)
                {
                    Assert.StartsWith("220 ", greeting);
                    Assert.StartsWith("250", await smtp.CommandAsync("EHLO client.test"));
                    var reply = await smtp.CommandAsync($"MAIL FROM:<{sender}>");
                    if (domain == "firma.de")
                    {
                        Assert.StartsWith("250 ", reply);
                        Assert.StartsWith("250 ", await smtp.CommandAsync("RCPT TO:<anna@firma.de>"));
                        Assert.StartsWith("354 ", await smtp.CommandAsync("DATA"));
                        await smtp.CommandAsync("From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Test\r\n\r\nHallo\r\n.");
                    }
                    else
                    {
                        Assert.StartsWith("550 ", reply);
                    }
                }
            }
            log.Dispose();

            // Das LF kommt beim Logger an …
            Assert.Contains(raw.Messages, m => m.Contains("\n" + Forged));
            // … aber im Protokoll bleibt jeder Eintrag eine Zeile.
            var entries = log.Since(0);
            Assert.All(entries, e => Assert.DoesNotContain(e.Message, IsLineBreak));
            Assert.Contains(entries, e => e.Message.Contains("scan\\n" + Forged));
            var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(dir, "relay-*.log")), Encoding.UTF8);
            Assert.Equal(entries.Count, lines.Length);
            Assert.DoesNotContain(lines, l => l.StartsWith("2026-01-01"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

/// <summary>Hält die Meldungen so fest, wie sie beim Logger ankommen (vor dem Bereinigen).</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Capture(this);
    public void Dispose() { }

    private sealed class Capture(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Messages.Enqueue(formatter(state, exception));
    }
}
