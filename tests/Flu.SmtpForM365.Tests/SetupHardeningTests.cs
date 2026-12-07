using System.Text;
using System.Web;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Setup;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flu.SmtpForM365.Tests;

/// <summary>
/// Absicherung von Einrichtung und Konfiguration: Hochkommas im Gruppennamen (OPATH), nur ein Einrichtungslauf
/// zur Zeit und Änderungsmeldungen in Speicherreihenfolge.
/// </summary>
public class SetupHardeningTests
{
    private static readonly SetupRequest ExistingGroup = new()
    {
        GroupAddress = "relay-absender@firma.de",
        CreateGroup = false,
        AllowLargeMessages = false,
    };

    // ------------------------------------------------------------------ N7: OPATH-Filter

    [Theory]
    [InlineData("O'Neil Absender")]
    [InlineData("x') -or (Name -like '*")]
    [InlineData("Typo’grafisch")]
    public async Task GroupNameWithApostropheStaysOneOpathString(string name)
    {
        using var h = new SetupHarness();
        var group = FakeMicrosoft365.Group(ExistingGroup.GroupAddress, name);
        h.M365.Groups[ExistingGroup.GroupAddress] = group;
        var dn = group["DistinguishedName"]!.GetValue<string>();

        var job = await h.RunAsync(ExistingGroup);

        Assert.Equal(JobState.Succeeded, job.State);
        var filter = Assert.Single(h.M365.Scopes)["RecipientFilter"]!.GetValue<string>();
        Assert.Equal(dn, ParseSingleEquals(filter, "MemberOfGroup"));
    }

    [Fact]
    public void OpathStringDoublesAllSingleQuotes()
    {
        Assert.Equal("'abc'", SetupService.OpathString("abc"));
        Assert.Equal("'O''Neil'", SetupService.OpathString("O'Neil"));
        Assert.Equal("'a‘‘b’’c‚‚d‛‛'", SetupService.OpathString("a‘b’c‚d‛"));
    }

    /// <summary>
    /// Liest „Eigenschaft -eq '…'“ nach PowerShell-Regeln und liefert den Wert. Schlägt fehl, wenn die Zeichenkette
    /// vorzeitig endet, also noch weitere Bedingungen folgen.
    /// </summary>
    private static string ParseSingleEquals(string filter, string property)
    {
        var prefix = property + " -eq ";
        Assert.StartsWith(prefix, filter);
        var rest = filter[prefix.Length..];
        Assert.True(IsQuote(rest[0]), "Der Wert beginnt nicht mit einem Hochkomma.");
        var value = new StringBuilder();
        for (var i = 1; i < rest.Length; i++)
        {
            if (!IsQuote(rest[i])) { value.Append(rest[i]); continue; }
            if (i + 1 < rest.Length && IsQuote(rest[i + 1])) { value.Append(rest[i]); i++; continue; }
            Assert.True(i == rest.Length - 1, $"Die Zeichenkette endet vorzeitig, danach folgt: {rest[(i + 1)..]}");
            return value.ToString();
        }
        Assert.Fail("Die Zeichenkette ist nicht abgeschlossen.");
        return "";
    }

    private static bool IsQuote(char c) => c is '\'' or '‘' or '’' or '‚' or '‛';

    // ------------------------------------------------------------------ N8: nur ein Lauf zur Zeit

    /// <summary>Hält den Tausch des Anmeldecodes an, bis der Test ihn freigibt.</summary>
    private sealed class SignInGate : DelegatingHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SignInGate(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null && (await request.Content.ReadAsStringAsync(ct)).Contains("grant_type=authorization_code"))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    private static SetupService NewSetup(SetupHarness h, HttpMessageHandler handler) => new(
        new SetupOptions
        {
            ClientId = FakeMicrosoft365.SetupClientId,
            ExchangeBaseUrl = "https://exo.test/",
            RedirectUri = "http://localhost:9025/setup/callback",
            PropagationTimeout = TimeSpan.FromSeconds(2),
            PropagationDelay = TimeSpan.FromMilliseconds(10),
        },
        h.Settings, h.Certificates, h.RelayTokens, new HttpClient(handler), NullLogger<SetupService>.Instance);

    private static (string State, string Challenge) Begin(SetupService setup, string user)
    {
        var q = HttpUtility.ParseQueryString(new Uri(setup.Start(ExistingGroup, user)).Query);
        return (q["state"]!, q["code_challenge"]!);
    }

    [Fact]
    public async Task SecondStartIsRefusedWhileSignInIsBeingCompleted()
    {
        using var h = new SetupHarness();
        h.M365.Groups[ExistingGroup.GroupAddress] = FakeMicrosoft365.Group(ExistingGroup.GroupAddress, "Absender");
        var gate = new SignInGate(h.M365);
        using var setup = NewSetup(h, gate);

        var (state, challenge) = Begin(setup, "erster");
        h.M365.ExpectedChallenge = challenge;
        var signIn = setup.CompleteSignInAsync(state, "code-1", null, null, CancellationToken.None);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Die Anmeldung ist zurück, der Code wird gerade getauscht: kein zweiter Lauf.
        Assert.Throws<InvalidOperationException>(() => setup.Start(ExistingGroup, "zweiter"));

        gate.Release.SetResult();
        await signIn;
        await setup.RunTask;
        Assert.Equal(JobState.Succeeded, setup.Current!.State);
        Assert.Equal("erster", setup.Current.StartedBy);
        Assert.Single(h.Certificates.Store);

        // Danach ist ein neuer Start wieder möglich.
        Begin(setup, "dritter");
        Assert.Equal(JobState.WaitingForSignIn, setup.Current!.State);
    }

    [Fact]
    public async Task SecondStartIsRefusedWhileRunning()
    {
        using var h = new SetupHarness();
        h.M365.Groups[ExistingGroup.GroupAddress] = FakeMicrosoft365.Group(ExistingGroup.GroupAddress, "Absender");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var setup = NewSetup(h, new BlockingExchange(h.M365, running, release));

        var (state, challenge) = Begin(setup, "erster");
        h.M365.ExpectedChallenge = challenge;
        await setup.CompleteSignInAsync(state, "code-1", null, null, CancellationToken.None);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(JobState.Running, setup.Current!.State);
        Assert.Throws<InvalidOperationException>(() => setup.Start(ExistingGroup, "zweiter"));

        release.SetResult();
        await setup.RunTask;
        Assert.Equal(JobState.Succeeded, setup.Current!.State);
        Assert.Single(h.Certificates.Store);
    }

    /// <summary>Hält den ersten Aufruf an Exchange an, also mitten im Einrichtungslauf.</summary>
    private sealed class BlockingExchange(HttpMessageHandler inner, TaskCompletionSource running, TaskCompletionSource release) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "exo.test")
            {
                running.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    [Fact]
    public async Task StartWhileWaitingForBrowserReplacesTheFirstRun()
    {
        using var h = new SetupHarness();
        h.M365.Groups[ExistingGroup.GroupAddress] = FakeMicrosoft365.Group(ExistingGroup.GroupAddress, "Absender");
        using var setup = NewSetup(h, h.M365);

        var (firstState, _) = Begin(setup, "erster");
        var (secondState, secondChallenge) = Begin(setup, "zweiter");

        // Die Rückkehr des ersten Laufs passt nicht mehr, nur der zweite läuft.
        await Assert.ThrowsAsync<SetupException>(() => setup.CompleteSignInAsync(firstState, "code-1", null, null, CancellationToken.None));
        h.M365.ExpectedChallenge = secondChallenge;
        await setup.CompleteSignInAsync(secondState, "code-1", null, null, CancellationToken.None);
        await setup.RunTask;

        Assert.Equal(JobState.Succeeded, setup.Current!.State);
        Assert.Equal("zweiter", setup.Current.StartedBy);
        Assert.Single(h.Certificates.Store);
    }

    [Fact]
    public async Task AbortedSignInDoesNotBlockTheNextStart()
    {
        using var h = new SetupHarness();
        var gate = new SignInGate(h.M365);
        using var setup = NewSetup(h, gate);

        var (state, challenge) = Begin(setup, "erster");
        h.M365.ExpectedChallenge = challenge;
        using var cts = new CancellationTokenSource();
        var signIn = setup.CompleteSignInAsync(state, "code-1", null, null, cts.Token);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);
        Assert.Equal(JobState.Failed, setup.Current!.State);
        Begin(setup, "zweiter");
        Assert.Equal("zweiter", setup.Current!.StartedBy);
    }

    // ------------------------------------------------------------------ N5: Änderungsmeldungen

    /// <summary>Hält einen Speichervorgang nach dem Schreiben an, bevor er die Änderung meldet.</summary>
    private sealed class PausingLogger : ILogger<SettingsStore>
    {
        private int _paused;
        public int? PauseThread { get; set; }
        public ManualResetEventSlim Paused { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) != "Konfiguration gespeichert.") return;
            if (Environment.CurrentManagedThreadId != PauseThread || Interlocked.Exchange(ref _paused, 1) == 1) return;
            Paused.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
        }
    }

    private static RelaySettings WithAllowList(RelaySettings s, string entry) => s with { Smtp = s.Smtp with { AllowList = [entry] } };

    [Fact]
    public async Task OlderSaveThatReportsLateIsNotDeliveredAfterNewerOne()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-changed-").FullName);
        try
        {
            var logger = new PausingLogger();
            var store = new SettingsStore(paths, logger);
            var seen = new List<(string Old, string Now)>();
            store.Changed += (old, now) => { lock (seen) seen.Add((string.Join(",", old.Smtp.AllowList), string.Join(",", now.Smtp.AllowList))); };

            // Speichern A (älter) hält vor der Meldung an, Speichern B (neuer) läuft komplett durch.
            var a = Task.Factory.StartNew(() =>
            {
                logger.PauseThread = Environment.CurrentManagedThreadId;
                return store.Save(WithAllowList(store.Current, "10.0.0.1"));
            }, TaskCreationOptions.LongRunning);
            Assert.True(logger.Paused.Wait(TimeSpan.FromSeconds(10)));
            Assert.Empty(store.Save(WithAllowList(store.Current, "10.0.0.2")));
            logger.Release.Set();
            Assert.Empty(await a);

            // Zuletzt gemeldet ist der neueste Stand; der ältere kommt nicht mehr hinterher.
            Assert.Equal(["10.0.0.2"], store.Current.Smtp.AllowList);
            Assert.Equal(("", "10.0.0.2"), Assert.Single(seen));
        }
        finally
        {
            try { Directory.Delete(paths.DataDirectory, true); } catch { /* egal */ }
        }
    }

    [Fact]
    public async Task ConcurrentSavesEndWithNewestStateAndConsistentChain()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-changed-").FullName);
        try
        {
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            var seen = new List<(RelaySettings Old, RelaySettings Now)>();
            store.Changed += (old, now) => { lock (seen) seen.Add((old, now)); };

            await Task.WhenAll(Enumerable.Range(0, 4).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                    Assert.Empty(store.Save(WithAllowList(store.Current, $"10.{t}.{i}.1")));
            })));

            Assert.NotEmpty(seen);
            Assert.Same(store.Current, seen[^1].Now);
            for (var i = 1; i < seen.Count; i++)
                Assert.Same(seen[i - 1].Now, seen[i].Old);
        }
        finally
        {
            try { Directory.Delete(paths.DataDirectory, true); } catch { /* egal */ }
        }
    }
}
