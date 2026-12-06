# Mitwirken / Contributing

Beiträge sind willkommen: Fehlerberichte, Verbesserungsvorschläge und Pull Requests.

1. Für größere Änderungen bitte zuerst ein Issue anlegen, damit wir den Weg abstimmen können.
2. Bauen und testen: `dotnet test FluSmtpForM365.slnx` (Windows, .NET SDK 10). Alle Tests müssen grün sein.
3. Neue Funktionen bitte mit Tests. Die End-to-End-Tests spielen Microsoft Graph und Exchange nach,
   ein echter Mandant ist nicht nötig.
4. Oberfläche und Meldungen sind deutsch. Code-Kommentare ebenfalls; englische Beiträge nehmen wir gern an.
5. Mit einem Pull Request stimmen Sie zu, dass Ihr Beitrag unter der Apache License 2.0 veröffentlicht wird.

Sicherheitslücken bitte nicht als Issue melden, sondern wie in [SECURITY.md](SECURITY.md) beschrieben.

---

Contributions are welcome. Please open an issue before larger changes, run `dotnet test FluSmtpForM365.slnx`
before submitting, and add tests for new features. By submitting a pull request you agree to license your
contribution under the Apache License 2.0.
