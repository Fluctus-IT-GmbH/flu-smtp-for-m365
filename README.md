# Fluctus SMTP for Microsoft 365

[![Build und Tests](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/actions/workflows/build.yml/badge.svg)](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/actions/workflows/build.yml)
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

Installation: MSI package from the [releases](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/releases), built and
test-installed by GitHub Actions. Requirements: Windows Server 2019 or later (x64); the .NET runtime is included. The user interface and the
documentation below are in German. Licensed under the [Apache License 2.0](LICENSE).

</details>

---

**Handbuch:** Jedes [Release](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/releases) enthält das Handbuch
`Fluctus-SMTP-for-Microsoft-365-Handbuch.pdf` mit Installation, Einrichtung, Betrieb und Fehlerbehebung
(Quelle: [docs/handbuch/Handbuch.md](docs/handbuch/Handbuch.md)).

## Auf einen Blick

| | |
|---|---|
| Plattform | Windows Server 2019 oder neuer (x64). Das MSI bringt die .NET-Laufzeit mit. |
| Dienst | `FluSmtpForM365`, läuft unter dem virtuellen Konto `NT SERVICE\FluSmtpForM365` |
| SMTP | Port 25 (einstellbar), optional STARTTLS, Freigabe nur für eingetragene IP-Adressen und Netze |
| Zustellung | Microsoft Graph, Anmeldung per Zertifikat (kein Client-Secret) |
| Rechte in Microsoft 365 | Exchange-RBAC für Anwendungen, begrenzt auf die Postfächer einer Gruppe |
| Mailgröße | bis ca. 3 MB (nur *Mail.Send*), umschaltbar auf bis zu 150 MB (zusätzlich *Mail.ReadWrite*) |
| Verwaltung | Weboberfläche unter `http://localhost:9025`, nur auf dem Server selbst, Windows-Anmeldung |
| Installation | MSI-Paket aus den [Releases](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/releases), auch unbeaufsichtigt (`msiexec /qn`) |
| Einrichtung | Assistent in der Verwaltung: als Administrator anmelden, den Rest richtet das Relay ein. Alternativ per PowerShell-Skript. |
| Daten | `%ProgramData%\Fluctus\SmtpForM365` (Konfiguration, Warteschlange, Protokolle) |

## Sicherheitskonzept

**Keine Verbindungen außer zu Microsoft 365.** Der Dienst sendet keine Telemetrie, lädt nichts aus dem Internet
nach und hat keinen eingebauten Updater. Updates installieren Sie selbst:

- Das MSI baut GitHub Actions nachvollziehbar aus dem Quellcode dieses Repositorys. `SHA256SUMS.txt` im Release
  enthält die Prüfsumme.
- Ist im Repository ein Code-Signing-Zertifikat hinterlegt, signiert der Workflow Programm und MSI (Authenticode).
- Das MSI bringt die .NET-Laufzeit mit. Sicherheitsupdates der Laufzeit kommen deshalb mit neuen Releases, nicht
  über Microsoft Update.

**Kein auslesbares Geheimnis.**

- **Zertifikat statt Secret.** Der Schlüssel des Anmeldezertifikats ist nicht exportierbar. Der Assistent legt
  es im eigenen Speicher des Dienstkontos ab, das Skript in `LocalMachine\My` mit Leserecht nur für Dienst und
  Administratoren. Die Konfiguration enthält nur den Fingerabdruck.
- **Geschütztes Datenverzeichnis.** Auf `%ProgramData%\Fluctus\SmtpForM365` haben nur SYSTEM, Administratoren
  und der Dienst Zugriff. Die Verwaltung prüft das laufend und warnt, wenn andere Rechte hinzukommen.
- **Eigenes Dienstkonto.** Der Dienst läuft nicht als LocalSystem, sondern unter einem virtuellen Konto.

**Rechte nur für die Relay-Postfächer.** Die Anwendung in Entra ID bekommt keine API-Berechtigungen. Die Rechte
vergibt Exchange-RBAC für Anwendungen, begrenzt auf die Mitglieder einer Sicherheitsgruppe: „Application
Mail.Send“ und, nur bei großen Mails, „Application Mail.ReadWrite“. Wer keine Begrenzung will, wählt „Alle
Postfächer“ (siehe [unten](#alle-postfächer-ohne-gruppe)). Tenant-weite Rechte wie *User.Read.All*
braucht der Dienst nicht. Die Verwaltung prüft die Rollen im Zugriffstoken und warnt, wenn die Anwendung doch
tenant-weite Rechte hat.

**Verwaltung nur lokal.** Die Weboberfläche lauscht nur auf `localhost`, verlangt eine Windows-Anmeldung
(lokale Administratoren oder freigegebene Gruppen, siehe [Zugriff auf die Verwaltung](#zugriff-auf-die-verwaltung))
und schützt schreibende Aufrufe gegen Cross-Site-Anfragen.

## Aufbau

```
Gerät ──SMTP──▶ Freigabeliste (IP) ──▶ Absenderprüfung ──▶ Warteschlange (Festplatte) ──▶ Microsoft Graph
                 554 bei fremder IP     550 bei fremdem      250 erst nach dem            sendMail (MIME)
                                        Absender             Speichern                    oder Entwurf + Upload
```

- **Annahme:** Nicht freigegebene IP-Adressen bekommen schon beim Verbindungsaufbau `554` und werden getrennt.
  Absender prüft das Relay bei `MAIL FROM`, die Größe ebenfalls schon dort. Nach den Daten prüft es die
  Kopfzeile `From` genauso: `550`, wenn der Absender nicht erlaubt ist oder `From` mehr als eine Adresse enthält.
- **Warteschlange:** Jede Mail liegt als `.eml` mit Begleitdatei auf der Festplatte, bevor das Gerät `250 OK`
  bekommt. Ein Neustart oder Stromausfall verliert keine angenommene Mail. Zugestellt wird mindestens einmal:
  Geht die Antwort von Microsoft Graph verloren, wiederholt das Relay die Zustellung, und die Mail kann in
  seltenen Fällen doppelt ankommen.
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

### 1. Programm installieren

Das MSI-Paket aus den [Releases](https://github.com/Fluctus-IT-GmbH/flu-smtp-for-m365/releases) laden und die
Prüfsumme mit `SHA256SUMS.txt` vergleichen:

```powershell
Get-FileHash .\FluSmtpForM365-1.0.0.msi -Algorithm SHA256
```

Dann per Doppelklick installieren oder unbeaufsichtigt, z. B. per Softwareverteilung:

```powershell
msiexec /i FluSmtpForM365-1.0.0.msi /qn /l*v install.log
```

Das MSI

- installiert das Programm mit .NET-Laufzeit nach `%ProgramFiles%\Fluctus\SmtpForM365`,
- richtet den Dienst `FluSmtpForM365` unter dem virtuellen Konto `NT SERVICE\FluSmtpForM365` ein
  (verzögerter Start, Neustart bei Absturz) und startet ihn,
- beschränkt `%ProgramData%\Fluctus\SmtpForM365` auf SYSTEM, Administratoren und den Dienst,
- legt die lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“ an (Zugriff auf die Verwaltung neben den
  Administratoren),
- legt eine Firewall-Regel für eingehendes SMTP an. Welche Geräte tatsächlich einliefern dürfen, bestimmt die
  IP-Freigabe in der Verwaltung.

Danach steht im Startmenü **Fluctus SMTP for Microsoft 365 – Verwaltung**. Der letzte Installationsschritt öffnet
die Verwaltung auf Wunsch direkt.

Für die Softwareverteilung lässt sich eine AD-Gruppe gleich mitgeben (siehe
[Zugriff auf die Verwaltung](#zugriff-auf-die-verwaltung)):

```powershell
msiexec /i FluSmtpForM365-1.0.2.msi /qn ADMINGROUPS="FIRMA\Relay-Admins"
```

Solange das MSI nicht signiert ist, warnt Windows SmartScreen beim Doppelklick („Unbekannter Herausgeber“).
Prüfen Sie dann die Prüfsumme und wählen **Weitere Informationen → Trotzdem ausführen**.

### 2. Microsoft 365 verbinden

Es gibt zwei Wege. Beide richten dasselbe ein: Anwendung ohne API-Berechtigungen, Zertifikat,
Exchange-RBAC für eine Gruppe.

- **Assistent in der Verwaltung (empfohlen):** Verwaltung öffnen, bei Microsoft 365 anmelden. Keine
  PowerShell-Module nötig. Setzt eine eingetragene [Einrichtungs-App](#einrichtungs-app) voraus.
- **PowerShell-Skript:** für Server ohne Browser oder ohne Einrichtungs-App.

#### Mit dem Assistenten

1. Auf dem Server `http://localhost:9025` öffnen, Reiter **Microsoft 365**. Ist dort ein Hinweis zu sehen, dass
   der Assistent nicht verfügbar ist, fehlt die Client-ID der [Einrichtungs-App](#einrichtungs-app).
2. Absender wählen: eine vorhandene E-Mail-aktivierte Sicherheitsgruppe, eine neue, deren Postfächer Sie gleich
   eintragen, oder **Alle Postfächer** (siehe [unten](#alle-postfächer-ohne-gruppe)). Optional ein
   **Versandpostfach** und die Verteilerlisten, für die es „Senden als“ bekommt
   (siehe [Absender ohne eigenes Postfach](#absender-ohne-eigenes-postfach)).
3. **Bei Microsoft 365 anmelden und einrichten** klicken und mit einem **Globalen Administrator** anmelden.
   Beim ersten Mal fragt Microsoft nach der Zustimmung für die Einrichtungs-App (in offiziellen Paketen die
   der Fluctus IT GmbH, bei eigenen Builds Ihre eigene, siehe [Einrichtungs-App](#einrichtungs-app)).

Danach richtet das Relay ein und zeigt jeden Schritt an:

| Schritt | Was passiert |
|---|---|
| Anmeldezertifikat | neues Zertifikat mit nicht exportierbarem Schlüssel im Speicher des Dienstkontos |
| Anwendung in Entra ID | „Fluctus SMTP for Microsoft 365 (SERVER)“, nur mit dem Zertifikat, **ohne API-Berechtigungen** |
| Unternehmensanwendung | Dienstprinzipal der Anwendung |
| Absendergruppe | vorhandene Gruppe prüfen oder neue Sicherheitsgruppe mit den Postfächern anlegen (entfällt bei „Alle Postfächer“) |
| Exchange-RBAC | Verwaltungsbereich nur für die Gruppe (oder ohne Bereich), Rolle „Application Mail.Send“ (und bei großen Mails „Application Mail.ReadWrite“); eigene Rollen eines anderen Bereichs oder ein nicht mehr gebrauchtes Mail.ReadWrite werden entfernt |
| Versandpostfach | Postfach prüfen, in die Absendergruppe aufnehmen, „Senden als“ für die angegebenen Verteilerlisten erteilen (`Add-RecipientPermission`); entfällt ohne Versandpostfach |
| Konfiguration | Mandant, Anwendung, Zertifikat und Versandpostfach eintragen, große Mails ein- oder ausschalten |
| Einrichtungs-App entfernen | die Einrichtungs-App wieder aus dem Mandanten löschen, ihre Zustimmung erlischt |
| Prüfung | das Relay meldet sich mit dem Zertifikat an; in Entra ID hat die Anwendung keine Berechtigungen, ihre Rechte kommen nur über Exchange-RBAC |

Direkt nach der ersten Zustimmung antwortet Microsoft manchmal noch mit „keine Berechtigung“, weil das erste
Token die neuen Rechte noch nicht enthält. Der Assistent holt dann ein neues Token und versucht es bis zu
90 Sekunden lang erneut. Bricht ein Lauf ab, löscht er das
Zertifikat wieder, das er gerade erzeugt hat.

**Nach der Einrichtung** zeigt der Reiter statt des Formulars die Karte **Verbunden mit Microsoft 365**: Mandant,
Anwendung, Gültigkeit des Zertifikats, Absender und die vergebenen Rechte. Dort gibt es zwei Aktionen:

- **Einrichtung ändern** öffnet das Formular mit den eingerichteten Werten, etwa um von einer Gruppe auf alle
  Postfächer zu wechseln oder große Mails ein- und auszuschalten. Der Lauf prüft alles, ergänzt, was fehlt, und
  entfernt eigene Rollen, die nicht mehr passen. Schalten Sie große Mails aus, verliert die Anwendung
  *Mail.ReadWrite*.
- **Zertifikat erneuern** erzeugt nur ein neues Anmeldezertifikat. Absender und Rechte bleiben, wie sie sind.

Beides braucht eine Anmeldung bei Microsoft. Der Schalter „Große Mails“ unter **Einstellungen** ändert keine
Rechte in Microsoft 365; dafür ist „Einrichtung ändern“ da.

**So funktioniert die Anmeldung:** Der Assistent nutzt den Autorisierungscode-Ablauf mit PKCE. Der Browser geht
zu `login.microsoftonline.com` und kommt zu `http://localhost:9025/setup/callback` zurück. Die Einrichtungs-App
ist ein öffentlicher Client ohne Geheimnis und hat nur delegierte Rechte: Sie kann nur, was der angemeldete
Administrator darf, und nur, solange er angemeldet ist. Die Token liegen nur im Arbeitsspeicher und werden nach
dem Lauf verworfen. Die Exchange-Schritte laufen über dieselbe REST-Schnittstelle, die das Modul
ExchangeOnlineManagement verwendet. Auf dem Server läuft dafür kein PowerShell.

#### Mit dem PowerShell-Skript

Voraussetzungen:

- PowerShell 5.1 oder 7, als Administrator gestartet
- Module `Microsoft.Graph.Authentication`, `Microsoft.Graph.Applications` und `ExchangeOnlineManagement`
- Ein Konto mit den Rollen *Anwendungsadministrator* und *Exchange-Administrator* für die einmalige Einrichtung
- Eine **E-Mail-aktivierte Sicherheitsgruppe** mit den Postfächern, über die das Relay senden darf,
  z. B. `relay-absender@firma.de`

Das MSI legt das Skript unter `Tools` ab. Mit `-Microsoft365Only` nutzt es die installierte Version:

```powershell
& "$env:ProgramFiles\Fluctus\SmtpForM365\Tools\Install-FluSmtpForM365.ps1" -Microsoft365Only `
    -TenantId firma.onmicrosoft.com `
    -SenderGroup relay-absender@firma.de `
    -AllowList 192.168.10.25, 192.168.20.0/24
```

Mit `-AllowLargeMessages` vergibt das Skript zusätzlich *Mail.ReadWrite* (im selben Bereich wie das Senden) und
schaltet große Mails ein. Statt `-SenderGroup` gibt `-AllMailboxes` alle Postfächer frei. Die Höchstgröße stellen Sie in der Verwaltung unter „Zustellung“ ein.

Das Skript

1. erzeugt das Anmeldezertifikat mit nicht exportierbarem Schlüssel,
2. registriert die Anwendung in Entra ID, ohne API-Berechtigungen,
3. legt in Exchange Online einen Verwaltungsbereich für die Gruppe an und vergibt die RBAC-Rollen,
4. trägt alles in die Konfiguration ein und startet den Dienst neu.

Ohne `-Microsoft365Only` installiert das Skript zusätzlich das Programm aus einem ZIP-Paket von `build.ps1`
(dafür braucht der Server die [ASP.NET Core Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0)).

Exchange übernimmt RBAC-Änderungen mit Verzögerung. Bis zu 2 Stunden nach der Einrichtung kann Graph
noch „Zugriff verweigert“ melden. Das Relay wiederholt solche Mails nicht automatisch, Sie können sie in der
Verwaltung unter „Fehlgeschlagen“ erneut senden.

#### Alle Postfächer (ohne Gruppe)

Mit **Alle Postfächer** (Assistent) bzw. `-AllMailboxes` (Skript) vergibt das Tool die RBAC-Rollen **ohne
Bereich**. Das Relay darf dann über jedes Postfach im Mandanten senden. Das ist bequem, wenn viele Geräte mit
unterschiedlichen Absendern arbeiten, heißt aber auch: Jedes freigegebene Gerät könnte im Namen jedes Postfachs
schreiben, etwa der Geschäftsführung.

Bitte in diesem Fall unter „Einstellungen“ die **erlaubten Absender** eintragen, z. B. `@firma.de` oder einzelne
Adressen. Die Verwaltung warnt, solange keine Absenderregel gesetzt ist. Mit großen Mails darf das Relay außerdem
alle Postfächer **lesen und ändern** (*Mail.ReadWrite*). Wer das nicht möchte, bleibt bei einer Gruppe oder
verzichtet auf große Mails.

Ein Wechsel zurück zu einer Gruppe ist jederzeit möglich: Ein neuer Lauf entfernt die Rollen ohne Bereich wieder.

### Nach der Einrichtung

1. Verwaltung auf dem Server öffnen: `http://localhost:9025`
2. Unter „Einstellungen“ die **IP-Freigaben** der Geräte eintragen, falls noch nicht geschehen.
3. Unter „Übersicht“ eine **Testmail** senden.
4. Die **Absenderregel** eintragen (Adressen oder Domains). Ohne Regel dürfen freigegebene Geräte jede
   Adresse aus der Gruppe nutzen.
5. Bei Bedarf **Benachrichtigungen** einschalten.
6. Geräte auf den Server und Port 25 umstellen.

### Absender ohne eigenes Postfach

Microsoft 365 sendet immer über ein Postfach. Für Absender, die keins sind, gibt es diese Wege:

| Absender | Was zu tun ist |
|---|---|
| Benutzer- oder freigegebenes Postfach (`vertrieb@firma.de`) | nichts, das Postfach muss in der Absendergruppe sein |
| Alias eines Postfachs (`noreply@firma.de`) | Postfach-Zuordnung `noreply@firma.de = relay@firma.de`; damit der Alias beim Empfänger ankommt, `Set-OrganizationConfig -SendFromAliasEnabled $true` |
| Verteilerliste (`info@firma.de`) | **Versandpostfach** eintragen und ihm „Senden als“ geben: im Assistenten oder mit `Add-RecipientPermission -Identity info@firma.de -Trustee relay@firma.de -AccessRights SendAs` |
| Adresse ohne Empfänger (`apps@firma.de`) | freigegebenes Postfach mit dieser Adresse anlegen (ohne Lizenz) oder **Absender umschreiben** einschalten |

Das Relay versucht zuerst das Postfach des Absenders. Meldet Graph `ErrorInvalidUser`, `ErrorSendAsDenied`,
`ResourceNotFound`, `MailboxNotEnabledForRESTAPI` oder `ErrorAccessDenied`, sendet es über das Versandpostfach im
Namen des Absenders. Mit „Absender umschreiben“ geht die Mail als letzter Ausweg vom Versandpostfach selbst
hinaus: Anzeigename „Name (absender@firma.de)“, `Reply-To` auf den ursprünglichen Absender, `X-Original-From`
in den Kopfzeilen. Den funktionierenden Weg merkt sich das Relay je Absender eine Stunde lang. Das
Versandpostfach muss im RBAC-Bereich liegen; der Assistent nimmt es dafür in die Absendergruppe auf.

Eigene Startparameter, etwa einen anderen Port für die Verwaltung, tragen Sie in
`%ProgramData%\Fluctus\SmtpForM365\appsettings.local.json` ein, z. B. `{ "Web": { "Port": 9030 } }`.
Diese Datei bleibt bei Updates erhalten.

### Zugriff auf die Verwaltung

Die Verwaltung öffnen dürfen:

| Wer | Hinweis |
|---|---|
| lokale Administratoren | nur mit erhöhten Rechten: Wegen der Benutzerkontensteuerung den Browser „Als Administrator ausführen“ |
| lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“ | legt das MSI an, Mitglieder pflegt ein lokaler Administrator |
| freigegebene Gruppen, z. B. aus dem AD | ausdrücklich eingetragen, siehe unten |

Eine **AD-Gruppe** geben Sie in `appsettings.local.json` frei und starten danach den Dienst neu:

```json
{ "Web": { "AdminGroups": [ "FIRMA\\Relay-Admins" ] } }
```

oder bei der Installation mit `ADMINGROUPS="FIRMA\Relay-Admins"` (mehrere durch Semikolon getrennt).

- Einträge immer mit Domäne (`FIRMA\Gruppe`) oder als SID. Ein Name ohne Domäne wird ignoriert, damit nicht
  versehentlich eine gleichnamige lokale Gruppe oder eine Gruppe aus einer anderen Domäne zählt.
- Die Freigabe ist bewusst nicht über die Oberfläche änderbar. Die Datei liegt im geschützten Datenverzeichnis,
  nur Administratoren können sie ändern.
- Wer Mitglieder einer freigegebenen Gruppe eintragen darf, hat damit Zugriff auf die Verwaltung. Prüfen Sie also
  in AD die Reiter „Verwaltet von“ und die delegierten Rechte der OU.
- Neue Mitgliedschaften wirken erst nach einer **neuen Windows-Anmeldung**. Auf einem Terminalserver bitte richtig
  abmelden, nur Trennen reicht nicht.

Ohne Zugriff zeigt die Verwaltung, welches Konto angemeldet ist, welche Gruppen zählen und ob nur die Erhöhung fehlt.

## Update

Das neue MSI einfach über die vorhandene Installation installieren (Doppelklick oder `msiexec /i … /qn`).
Das MSI ersetzt die alte Version.

Konfiguration und Warteschlange bleiben erhalten. Mails, die während des kurzen Neustarts ankommen, puffern die
Geräte selbst und senden sie erneut.

## Protokolle und Aufbewahrung

Das Relay schreibt jeden Tag eine Datei `logs\relay-JJJJMMTT.log` im Datenverzeichnis. Warnungen und Fehler stehen
zusätzlich in der Windows-Ereignisanzeige (Anwendung, Quelle „FluSmtpForM365“).

Alte Dateien löscht das Relay selbst, alle sechs Stunden und sofort nach dem Speichern eines kürzeren Zeitraums.
Einstellbar unter **Einstellungen → Aufbewahrung**:

| Was | Standard | Bereich |
|---|---|---|
| Protokolldateien | 30 Tage | 1–3650 Tage |
| Fehlgeschlagene Mails | 14 Tage | 1–365 Tage |

In `config.json` stehen die Werte unter `logs.retentionDays` und `delivery.failedRetentionDays`. Die
Ereignisanzeige verwaltet Windows selbst.

## Zertifikat erneuern

Das Anmeldezertifikat gilt zwei Jahre. Die Verwaltung warnt 30 Tage vorher, auf Wunsch auch per Mail.
Am einfachsten erneuern Sie es im Reiter **Microsoft 365** mit **Zertifikat erneuern** oder per Skript:

```powershell
& "$env:ProgramFiles\Fluctus\SmtpForM365\Tools\Install-FluSmtpForM365.ps1" -Microsoft365Only -RenewCertificate -TenantId firma.onmicrosoft.com
```

## Deinstallation

Unter **Einstellungen → Apps → Installierte Apps** „Fluctus SMTP for Microsoft 365“ deinstallieren oder:

```powershell
msiexec /x FluSmtpForM365-1.0.0.msi /qn
```

Das entfernt Programm, Dienst, Firewall-Regel und lokale Gruppe. Konfiguration, Warteschlange und Protokolle in
`%ProgramData%\Fluctus\SmtpForM365` bleiben erhalten, ebenso die Anwendung und die RBAC-Einträge in Microsoft 365.
Die entfernt bei Bedarf `Uninstall-FluSmtpForM365.ps1 -RemoveData -RemoveMicrosoft365` aus dem Quellcode-Paket.

## Einrichtungs-App

Der Assistent meldet sich über eine mandantenfähige **Einrichtungs-App** bei Microsoft an. Sie wird **einmal beim
Herausgeber** registriert und funktioniert danach in jedem Mandanten. Kunden registrieren nichts: Sie melden sich
im Assistenten an, stimmen einmal zu, und das Tool richtet alles ein. Am Ende entfernt der Assistent die App
wieder aus dem Kundenmandanten.

Die App ist ein öffentlicher Client ohne Geheimnis und hat nur delegierte Rechte: Microsoft Graph `User.Read` und
`Application.ReadWrite.All`, Exchange Online `Exchange.Manage`. Sie kann also nur, was der angemeldete
Administrator darf, und nur, solange er angemeldet ist.

**Registrieren (einmalig, ein Befehl):** Das Skript legt die App mit allen Einstellungen an und trägt die
Client-ID als GitHub-Variable `SETUP_CLIENT_ID` ein. Ab dem nächsten Release ist der Assistent in jedem MSI aktiv.

```powershell
.\tools\Register-SetupApp.ps1 -GitHubRepository Fluctus-IT-GmbH/flu-smtp-for-m365
```

Es braucht das Modul `Microsoft.Graph.Authentication` und ein Konto mit der Rolle *Anwendungsadministrator*.
Empfohlen ist danach die **Herausgeberüberprüfung** in Entra ID (Branding & Eigenschaften): Dann zeigt die
Zustimmungsseite den Herausgeber als verifiziert.

Wer selbst baut, kann mit demselben Skript eine eigene Einrichtungs-App anlegen. Für ein bereits installiertes MSI
tragen Sie die Client-ID in `%ProgramData%\Fluctus\SmtpForM365\appsettings.local.json` ein und starten den Dienst
neu: `{ "Setup": { "ClientId": "<Client-ID>" } }`.

## Sicherheitsupdates

Das Repository prüft sich selbst auf bekannte Sicherheitslücken und schließt sie automatisch:

| Was | Wie |
|---|---|
| Lücken in Paketen | Jeder Build prüft alle direkten und indirekten NuGet-Pakete gegen die GitHub Advisory Database (NuGet Audit) und schlägt bei mittlerer oder höherer Schwere fehl. |
| Korrektur | Dependabot erstellt bei einer neuen Lücke sofort einen Pull Request, sonst täglich für Paket-Updates und wöchentlich für GitHub Actions. |
| Übernahme | Für Sicherheits-, Patch- und Minor-Updates schaltet ein Workflow die automatische Übernahme ein. Dass vorher Tests, MSI-Build und Testinstallation grün sein müssen, stellt der Branchschutz sicher (siehe unten). |
| Veröffentlichung | Täglich prüft ein Workflow, ob es seit dem letzten Release Paket-Updates oder eine neue .NET-Laufzeit gibt, und veröffentlicht dann automatisch ein geprüftes Patch-Release. |

Dazu gehören zwei Einstellungen im Repository, die nicht im Code stehen und sich hier deshalb nicht nachprüfen
lassen: ein Branchschutz für `main`, der die Prüfung `build` verlangt, und Secret Scanning mit Push-Schutz.
Wer das Repository übernimmt oder forkt, muss beides selbst einschalten.

Auf den Servern kommt ein Update an, sobald das neue MSI installiert wird, etwa über die Softwareverteilung.
Das Tool selbst lädt bewusst nichts automatisch nach (siehe [Sicherheitskonzept](#sicherheitskonzept)).

## Entwicklung

| Aufgabe | Befehl |
|---|---|
| Bauen | `dotnet build FluSmtpForM365.slnx` |
| Tests | `dotnet test FluSmtpForM365.slnx` |
| ZIP-Paket für das Skript | `.\build.ps1` (optional `-SigningThumbprint <Fingerabdruck>` und `-SetupClientId <Client-ID>`) |
| MSI bauen | `dotnet publish src\Flu.SmtpForM365 -c Release -r win-x64 --self-contained -o artifacts\publish`, dann `dotnet build installer -c Release` |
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

Das MSI baut GitHub Actions bei jedem Push. Danach installiert der Workflow es auf einem frischen Windows,
spielt ein Update ein, deinstalliert es wieder und prüft dabei Dienst, Rechte, Firewall-Regel, SMTP und
Verwaltung ([`installer/Test-Installer.ps1`](installer/Test-Installer.ps1)). Ein Tag `v1.2.3` veröffentlicht das
geprüfte MSI als Release. Gebaut wird mit WiX Toolset 5 (MS-RL).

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
