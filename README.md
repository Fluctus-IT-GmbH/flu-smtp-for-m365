# Fluctus SMTP for Microsoft 365

[![Build und Tests](https://github.com/SvenBalje/flu-smtp-for-m365/actions/workflows/build.yml/badge.svg)](https://github.com/SvenBalje/flu-smtp-for-m365/actions/workflows/build.yml)
[![Lizenz: Apache 2.0](https://img.shields.io/badge/Lizenz-Apache%202.0-0A56C7.svg)](LICENSE)

Scanner, Multifunktionsgeräte, Fachanwendungen und Überwachungssysteme senden ihre Mails per SMTP an das Relay.
Das Relay stellt sie über Microsoft Graph aus einem Microsoft-365-Postfach zu. SMTP-AUTH, Basic Auth und ein
Connector mit fester IP sind dafür nicht nötig.

Fluctus IT GmbH · Digitale Abläufe, die einfach funktionieren.

<details>
<summary><strong>English summary</strong></summary>

**Fluctus SMTP for Microsoft 365** is a Windows service that accepts mail from devices and applications via
SMTP (scanners, printers, line-of-business software, monitoring) and delivers it through Microsoft Graph.
No SMTP AUTH, no basic authentication and no inbound connector are required.

- **Least privilege:** the Entra ID application has no API permissions. Sending rights come from Exchange RBAC
  for applications, scoped to the mailboxes of one security group.
- **No secrets:** sign-in with a certificate whose private key is non-exportable. No client secret.
- **Setup wizard:** a Global Administrator signs in once in the local web console; the service creates the
  certificate, the application, the RBAC scope and the configuration, then removes the setup app again.
  A PowerShell script is available as an alternative.
- **Reliable delivery:** mails are stored on disk before `250 OK`, retried with back-off, and large messages
  (up to 150 MB, optional) are sent via draft and upload session.
- **Local web console** on `http://localhost:9025` with Windows authentication.
- **No phone-home:** the service connects to Microsoft 365 only. No telemetry, no self-updater.

Requirements: Windows Server 2019 or later, ASP.NET Core Runtime 10 (x64). The user interface and the
documentation below are in German. Licensed under the [Apache License 2.0](LICENSE).

</details>

---

## Auf einen Blick

| | |
|---|---|
| Plattform | Windows Server 2019 oder neuer, ASP.NET Core Runtime 10 (x64) |
| Dienst | `FluSmtpForM365`, läuft unter dem virtuellen Konto `NT SERVICE\FluSmtpForM365` |
| SMTP | Port 25 (einstellbar), optional STARTTLS, Freigabe nur für eingetragene IP-Adressen und Netze |
| Zustellung | Microsoft Graph, Anmeldung per Zertifikat (kein Client-Secret) |
| Rechte in Microsoft 365 | Exchange-RBAC für Anwendungen, begrenzt auf die Postfächer einer Gruppe |
| Mailgröße | bis ca. 3 MB (nur *Mail.Send*), umschaltbar auf bis zu 150 MB (zusätzlich *Mail.ReadWrite*) |
| Verwaltung | Weboberfläche unter `http://localhost:9025`, nur auf dem Server selbst, Windows-Anmeldung |
| Einrichtung | Assistent in der Verwaltung: als Administrator anmelden, den Rest richtet das Relay ein |
| Daten | `%ProgramData%\Fluctus\SmtpForM365` (Konfiguration, Warteschlange, Protokolle) |

## Sicherheitskonzept

**Keine Verbindungen außer zu Microsoft 365.** Der Dienst sendet keine Telemetrie, lädt nichts aus dem Internet
nach und hat keinen eingebauten Updater. Updates kommen als Paket, das `build.ps1` erzeugt:

- Offizielle Pakete der Fluctus IT GmbH sind mit deren Code-Signing-Zertifikat signiert (Authenticode).
- `SHA256SUMS.txt` enthält die Prüfsummen aller Dateien.
- `Install-FluSmtpForM365.ps1 -RequireSignature` installiert nur gültig signierte Dateien.
- Die .NET-Laufzeit hält Microsoft Update aktuell.

**Kein auslesbares Geheimnis.**

- **Zertifikat statt Secret.** Der Schlüssel des Anmeldezertifikats ist nicht exportierbar. Der Assistent legt
  es im eigenen Speicher des Dienstkontos ab, das Skript in `LocalMachine\My` mit Leserecht nur für Dienst und
  Administratoren. Die Konfiguration enthält nur den Fingerabdruck.
- **Geschütztes Datenverzeichnis.** Auf `%ProgramData%\Fluctus\SmtpForM365` haben nur SYSTEM, Administratoren
  und der Dienst Zugriff. Die Verwaltung prüft das laufend und warnt, wenn andere Rechte hinzukommen.
- **Eigenes Dienstkonto.** Der Dienst läuft nicht als LocalSystem, sondern unter einem virtuellen Konto.

**Rechte nur für die Relay-Postfächer.** Die Anwendung in Entra ID bekommt keine API-Berechtigungen. Die Rechte
vergibt Exchange-RBAC für Anwendungen, begrenzt auf die Mitglieder einer Sicherheitsgruppe: „Application
Mail.Send“ und, nur bei großen Mails, „Application Mail.ReadWrite“. Tenant-weite Rechte wie *User.Read.All*
braucht der Dienst nicht. Die Verwaltung prüft die Rollen im Zugriffstoken und warnt, wenn die Anwendung doch
tenant-weite Rechte hat.

**Verwaltung nur lokal.** Die Weboberfläche lauscht nur auf `localhost`, verlangt eine Windows-Anmeldung
(lokale Administratoren oder eine eigene Gruppe) und schützt schreibende Aufrufe gegen Cross-Site-Anfragen.

## Aufbau

```
Gerät ──SMTP──▶ Freigabeliste (IP) ──▶ Absenderprüfung ──▶ Warteschlange (Festplatte) ──▶ Microsoft Graph
                 554 bei fremder IP     550 bei fremdem      250 erst nach dem            sendMail (MIME)
                                        Absender             Speichern                    oder Entwurf + Upload
```

- **Annahme:** Nicht freigegebene IP-Adressen bekommen schon beim Verbindungsaufbau `554` und werden getrennt.
  Absender prüft das Relay bei `MAIL FROM`, die Größe ebenfalls schon dort.
- **Warteschlange:** Jede Mail liegt als `.eml` mit Begleitdatei auf der Festplatte, bevor das Gerät `250 OK`
  bekommt. Ein Neustart oder Stromausfall verliert keine Mail.
- **Empfänger:** Maßgeblich ist der SMTP-Umschlag. Bcc-Empfänger stehen nur dort und werden korrekt übernommen.
  Empfänger aus den Kopfzeilen, die nicht im Umschlag stehen, bekommen keine Kopie.
- **Kleine Mails** (bis ca. 3 MB) gehen unverändert als MIME über `sendMail`. Dafür reicht *Mail.Send*.
- **Große Mails** (bis 150 MB, wenn eingeschaltet) gehen als Entwurf mit Anhängen. Große Anhänge lädt das Relay
  blockweise über eine Upload-Session hoch. Der Fortschritt wird gespeichert: Eine unterbrochene Zustellung
  macht dort weiter, wo sie aufgehört hat, und verschickt die Mail nicht doppelt.
- **Fehler:** Vorübergehende Fehler (Drosselung, Netzwerk, Störungen bei Microsoft) wiederholt das Relay mit
  wachsendem Abstand und beachtet `Retry-After`. Endgültige Fehler (z. B. Postfach nicht im RBAC-Bereich)
  landen sofort unter „Fehlgeschlagen“. Auf Wunsch kommt eine Benachrichtigung per Mail.

## Installation

Es gibt zwei Wege. Beide richten dasselbe ein: Anwendung ohne API-Berechtigungen, Zertifikat,
Exchange-RBAC für eine Gruppe.

- **Assistent in der Verwaltung (empfohlen):** Programm installieren, Verwaltung öffnen, bei Microsoft 365
  anmelden. Keine PowerShell-Module nötig.
- **PowerShell-Skript:** für Server ohne Browser oder wenn die Einrichtungs-App nicht verwendet werden soll.

### Mit dem Assistenten

1. Programm und Dienst installieren:

   ```powershell
   .\Install-FluSmtpForM365.ps1 -SkipMicrosoft365 -AllowList 192.168.10.25, 192.168.20.0/24 -RequireSignature
   ```

2. Auf dem Server `http://localhost:9025` öffnen, Reiter **Microsoft 365**.
3. Absendergruppe wählen: eine vorhandene E-Mail-aktivierte Sicherheitsgruppe oder eine neue, deren
   Postfächer Sie gleich eintragen.
4. **Bei Microsoft 365 anmelden und einrichten** klicken und mit einem **Globalen Administrator** anmelden.
   Beim ersten Mal fragt Microsoft nach der Zustimmung für die Einrichtungs-App (in offiziellen Paketen die
   der Fluctus IT GmbH, bei eigenen Builds Ihre eigene, siehe [Einrichtungs-App](#einrichtungs-app)).

Danach richtet das Relay ein und zeigt jeden Schritt an:

| Schritt | Was passiert |
|---|---|
| Anmeldezertifikat | neues Zertifikat mit nicht exportierbarem Schlüssel im Speicher des Dienstkontos |
| Anwendung in Entra ID | „Fluctus SMTP for Microsoft 365 (SERVER)“, nur mit dem Zertifikat, **ohne API-Berechtigungen** |
| Unternehmensanwendung | Dienstprinzipal der Anwendung |
| Absendergruppe | vorhandene Gruppe prüfen oder neue Sicherheitsgruppe mit den Postfächern anlegen |
| Exchange-RBAC | Verwaltungsbereich nur für die Gruppe, Rolle „Application Mail.Send“ (und bei großen Mails „Application Mail.ReadWrite“) |
| Konfiguration | Mandant, Anwendung und Zertifikat eintragen |
| Einrichtungs-App entfernen | die Einrichtungs-App wieder aus dem Mandanten löschen, ihre Zustimmung erlischt |
| Prüfung | das Relay meldet sich mit dem Zertifikat an und hat keine tenant-weiten Rechte |

Ein zweiter Lauf prüft alles und ergänzt nur, was fehlt. Mit „Neues Anmeldezertifikat erzeugen“ erneuert er
das Zertifikat.

**So funktioniert die Anmeldung:** Der Assistent nutzt den Autorisierungscode-Ablauf mit PKCE. Der Browser geht
zu `login.microsoftonline.com` und kommt zu `http://localhost:9025/setup/callback` zurück. Die Einrichtungs-App
ist ein öffentlicher Client ohne Geheimnis und hat nur delegierte Rechte: Sie kann nur, was der angemeldete
Administrator darf, und nur, solange er angemeldet ist. Die Token liegen nur im Arbeitsspeicher und werden nach
dem Lauf verworfen. Die Exchange-Schritte laufen über dieselbe REST-Schnittstelle, die das Modul
ExchangeOnlineManagement verwendet. Auf dem Server läuft dafür kein PowerShell.

### Mit dem PowerShell-Skript

#### Voraussetzungen

- Windows Server mit [ASP.NET Core Runtime 10 (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)
- PowerShell 5.1 oder 7, als Administrator gestartet
- Module `Microsoft.Graph.Authentication`, `Microsoft.Graph.Applications` und `ExchangeOnlineManagement`
- Ein Konto mit den Rollen *Anwendungsadministrator* und *Exchange-Administrator* für die einmalige Einrichtung
- Eine **E-Mail-aktivierte Sicherheitsgruppe** mit den Postfächern, über die das Relay senden darf,
  z. B. `relay-absender@firma.de`

#### Neu einrichten

```powershell
.\Install-FluSmtpForM365.ps1 -TenantId firma.onmicrosoft.com `
    -SenderGroup relay-absender@firma.de `
    -AllowList 192.168.10.25, 192.168.20.0/24 `
    -RequireSignature
```

Mit `-AllowLargeMessages` vergibt das Skript zusätzlich *Mail.ReadWrite* (ebenfalls nur für die Gruppe) und
schaltet große Mails ein. Die Höchstgröße stellen Sie in der Verwaltung unter „Zustellung“ ein.

Das Skript

1. kopiert die Programmdateien nach `%ProgramFiles%\Fluctus\SmtpForM365` und richtet den Dienst ein,
2. beschränkt das Datenverzeichnis auf SYSTEM, Administratoren und den Dienst,
3. legt die lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“ an (Zugriff auf die Verwaltung neben den Administratoren),
4. erzeugt das Anmeldezertifikat,
5. registriert die Anwendung in Entra ID, ohne API-Berechtigungen,
6. legt in Exchange Online einen Verwaltungsbereich für die Gruppe an und vergibt die RBAC-Rollen,
7. trägt alles in die Konfiguration ein und startet den Dienst.

Exchange übernimmt RBAC-Änderungen mit Verzögerung. Bis zu einer Stunde nach der Einrichtung kann Graph
noch „Zugriff verweigert“ melden. Das Relay wiederholt solche Mails nicht automatisch, Sie können sie in der
Verwaltung unter „Fehlgeschlagen“ erneut senden.

### Nach der Einrichtung

1. Verwaltung auf dem Server öffnen: `http://localhost:9025`
2. Unter „Übersicht“ eine **Testmail** senden.
3. Die **Absenderregel** eintragen (Adressen oder Domains). Ohne Regel dürfen freigegebene Geräte jede
   Adresse aus der Gruppe nutzen.
4. Bei Bedarf **Benachrichtigungen** einschalten.
5. Geräte auf den Server und Port 25 umstellen.

## Update

1. Neues Paket entpacken und `SHA256SUMS.txt` mit der veröffentlichten Prüfsumme vergleichen.
2. Installieren, ohne Microsoft 365 anzufassen:

```powershell
.\Install-FluSmtpForM365.ps1 -SkipMicrosoft365 -RequireSignature
```

Konfiguration und Warteschlange bleiben erhalten. Mails, die während des kurzen Neustarts ankommen, puffern die
Geräte selbst und senden sie erneut.

## Zertifikat erneuern

Das Anmeldezertifikat gilt zwei Jahre. Die Verwaltung warnt 30 Tage vorher, auf Wunsch auch per Mail.
Am einfachsten erneuern Sie es mit dem Assistenten („Neues Anmeldezertifikat erzeugen“) oder per Skript:

```powershell
.\Install-FluSmtpForM365.ps1 -RenewCertificate -TenantId firma.onmicrosoft.com
```

## Deinstallation

```powershell
.\Uninstall-FluSmtpForM365.ps1                                    # nur Programm und Dienst
.\Uninstall-FluSmtpForM365.ps1 -RemoveData -RemoveMicrosoft365    # alles, auch Anwendung und RBAC
```

## Einrichtungs-App

Der Assistent braucht eine mandantenfähige Einrichtungs-App. In den offiziellen Paketen der Fluctus IT GmbH ist
deren App schon eingetragen. Wer selbst baut, registriert einmal eine eigene App in seinem Mandanten. Sie gilt
dann für alle Mandanten, die Sie damit einrichten. Ohne Client-ID ist der Assistent aus, die Einrichtung geht
dann mit dem PowerShell-Skript.

1. Entra ID → App-Registrierungen → **Neue Registrierung**
   - Name: z. B. `SMTP for Microsoft 365 – Einrichtung`
   - Unterstützte Kontotypen: **Konten in einem beliebigen Organisationsverzeichnis** (mehrinstanzenfähig)
   - Umleitungs-URI: Plattform **Öffentlicher Client/nativ (mobil und Desktop)**, `http://localhost/setup/callback`
2. Unter **Authentifizierung** zusätzlich `http://127.0.0.1/setup/callback` eintragen. Bei diesen
   Loopback-Adressen ignoriert Microsoft den Port, deshalb funktioniert jeder Verwaltungsport.
3. Unter **API-Berechtigungen** nur **delegierte** Berechtigungen eintragen:
   - Microsoft Graph: `User.Read`, `Application.ReadWrite.All`
   - Office 365 Exchange Online: `Exchange.Manage`
4. Kein Geheimnis, kein Zertifikat, keine Anwendungsberechtigungen.
5. Empfohlen: **Herausgeberüberprüfung** über das Microsoft-Partnerkonto. Dann zeigt die Zustimmungsseite
   Ihren Firmennamen als verifizierten Herausgeber.
6. Die Anwendungs-ID (Client-ID) beim Bauen mitgeben:

   ```powershell
   .\build.ps1 -SigningThumbprint <Fingerabdruck> -SetupClientId <Client-ID>
   ```

   Oder nachträglich in `appsettings.json` unter `Setup:ClientId` eintragen.

## Entwicklung

| Aufgabe | Befehl |
|---|---|
| Bauen | `dotnet build FluSmtpForM365.slnx` |
| Tests | `dotnet test FluSmtpForM365.slnx` |
| Paket erzeugen | `.\build.ps1` (optional `-SigningThumbprint <Fingerabdruck>` und `-SetupClientId <Client-ID>`) |
| Lokal starten | `ASPNETCORE_ENVIRONMENT=Development`, dann `Flu.SmtpForM365.exe` aus `bin\Debug\…` |

Im Entwicklungsmodus liegen die Daten unter `%TEMP%\FluSmtpForM365-dev`, und die Anmeldung an der Verwaltung
ist abgeschaltet. Das geht nur in einem Debug-Build, ein Release-Paket ignoriert die Einstellung.

Die Tests des Assistenten spielen Entra-Anmeldung, Graph und Exchange nach. Sie prüfen PKCE und state, die
angelegten Objekte, die Begrenzung auf die Gruppe, einen zweiten Lauf ohne Änderungen, die Zertifikatserneuerung
und typische Fehler. Ein Test legt ein echtes Zertifikat im Speicher des aktuellen Benutzers an und löscht es
danach wieder.

Die übrigen Tests decken Freigabeliste, Konfigurationsprüfung, Aufbereitung der Mails (Umschlag, Bcc, UTF-8-Kopfzeilen,
Anhänge, Inline-Bilder) und die Fehlerbehandlung ab. Die End-to-End-Tests starten SMTP-Server und Warteschlange
wie im Dienst, senden per SMTP und prüfen die Anfragen an einen simulierten Graph-Endpunkt: direkter Versand,
Entwurf mit Upload-Session, Abweisung fremder IPs und Absender, Drosselung und endgültige Fehler.

Technik: .NET 10 (LTS), ASP.NET Core, [SmtpServer](https://github.com/cosullivan/SmtpServer),
[MimeKit](https://github.com/jstedfast/MimeKit), MSAL. Microsoft Graph wird direkt über REST angesprochen.

## Mitwirken und Sicherheit

Fehlerberichte und Pull Requests sind willkommen, siehe [CONTRIBUTING.md](CONTRIBUTING.md).
Sicherheitslücken bitte nicht als Issue melden, sondern wie in [SECURITY.md](SECURITY.md) beschrieben.

## Lizenz

Copyright 2026 Fluctus IT GmbH. Veröffentlicht unter der [Apache License 2.0](LICENSE).

Die Namen „Fluctus“ und „Fluctus IT GmbH“ sowie die Fluctus-Logos sind Marken der Fluctus IT GmbH und von der
Lizenz ausgenommen (siehe [NOTICE](NOTICE)). Abgewandelte Versionen dürfen sie nicht so verwenden, dass der
Eindruck entsteht, sie stammten von Fluctus. Komponenten Dritter und ihre Lizenzen:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Microsoft, Microsoft 365, Exchange Online und Entra ID sind Marken der Microsoft-Unternehmensgruppe. Dieses
Projekt steht in keiner Verbindung zu Microsoft.

---

Fluctus IT GmbH · +49 40 999996-400 · [www.fluctus-it.com](https://www.fluctus-it.com)
