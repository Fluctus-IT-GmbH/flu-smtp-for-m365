# Fluctus SMTP for Microsoft 365

## Über dieses Handbuch

Dieses Handbuch richtet sich an alle, die Fluctus SMTP for Microsoft 365 installieren, einrichten und betreiben. Es führt Sie von der Installation über die Verbindung mit Microsoft 365 bis zum täglichen Betrieb und hilft bei Fehlern.

Alle Namen, Adressen und Netze in den Beispielen sind Platzhalter, etwa firma.de, FIRMA\Relay-Admins oder 192.168.10.25. Ersetzen Sie sie durch Ihre eigenen Werte.

Das Handbuch beschreibt den Stand des Releases, dem es beiliegt. Die jeweils aktuelle Fassung, die Änderungen jeder Version und den Quellcode finden Sie auf der GitHub-Seite des Projekts, von der Sie das Paket geladen haben.

## Überblick

### Wofür das Relay da ist

Viele Geräte und Programme können Mails nur per SMTP versenden: Scanner und Multifunktionsgeräte, Fachanwendungen, Warenwirtschaft, Überwachungssysteme. Microsoft 365 schaltet die dafür früher übliche Anmeldung mit Benutzername und Kennwort (SMTP-AUTH, Basic Auth) schrittweise ab.

Fluctus SMTP for Microsoft 365 schließt diese Lücke. Das Relay läuft als Windows-Dienst in Ihrem Netz, nimmt die Mails der Geräte per SMTP an und stellt sie über Microsoft Graph aus einem Microsoft-365-Postfach zu. Die Geräte brauchen dafür weder ein Kennwort noch eine Änderung außer der Serveradresse. In Microsoft 365 ist weder SMTP-AUTH noch ein Connector mit fester IP-Adresse nötig.

### So funktioniert es

1. Ein Gerät verbindet sich per SMTP mit dem Relay, standardmäßig auf Port 25.
2. Das Relay prüft, ob die IP-Adresse des Geräts freigegeben ist. Fremde Adressen weist es sofort ab.
3. Das Relay prüft den Absender im SMTP-Umschlag und in der Kopfzeile From sowie die Größe der Mail.
4. Die Mail wird auf der Festplatte gespeichert. Erst danach bekommt das Gerät die Bestätigung. Ein Neustart oder Stromausfall verliert keine angenommene Mail.
5. Das Relay meldet sich mit einem Zertifikat bei Microsoft 365 an und sendet die Mail über das Postfach des Absenders.
6. Bei vorübergehenden Störungen versucht es die Zustellung mit wachsendem Abstand erneut. Endgültige Fehler zeigt die Verwaltung unter „Fehlgeschlagen“, auf Wunsch auch per Mail.

Hinweis: Das Relay stellt jede Mail mindestens einmal zu. Geht die Antwort von Microsoft 365 unterwegs verloren, wiederholt es die Zustellung. In seltenen Fällen kommt eine Mail dann doppelt an.

### Auf einen Blick

| Thema | Beschreibung |
|---|---|
| Plattform | Windows Server 2019 oder neuer (x64). Die .NET-Laufzeit ist im Paket enthalten. |
| Dienst | FluSmtpForM365, läuft unter dem eigenen virtuellen Konto NT SERVICE\FluSmtpForM365 |
| Empfang | SMTP auf Port 25 (einstellbar), optional verschlüsselt mit STARTTLS, nur von freigegebenen IP-Adressen |
| Zustellung | Microsoft Graph, Anmeldung per Zertifikat, kein Kennwort und kein Client-Secret |
| Rechte | Exchange-RBAC für Anwendungen, auf Wunsch begrenzt auf die Postfächer einer Gruppe |
| Mailgröße | bis etwa 3 MB, umschaltbar auf bis zu 150 MB |
| Verwaltung | Weboberfläche unter http://localhost:9025, nur auf dem Server selbst, mit Windows-Anmeldung |
| Einrichtung | Assistent in der Verwaltung oder PowerShell-Skript |
| Daten | %ProgramData%\Fluctus\SmtpForM365 |

### Voraussetzungen

- Ein Windows-Server ab Windows Server 2019 (x64) in dem Netz, aus dem die Geräte senden. Ein kleiner virtueller Server reicht.
- Ausgehende HTTPS-Verbindungen (Port 443) vom Server zu Microsoft 365: login.microsoftonline.com und graph.microsoft.com, für die Einrichtung zusätzlich outlook.office365.com.
- Ein Microsoft-365-Mandant mit Exchange Online.
- Für die Einrichtung einmalig ein Konto mit der Rolle Globaler Administrator. Mit dem PowerShell-Skript genügen die Rollen Anwendungsadministrator und Exchange-Administrator.
- Für die Installation lokale Administratorrechte auf dem Server.

## Sicherheit

Das Relay ist so gebaut, dass es möglichst wenig darf und nichts preisgibt, was sich missbrauchen ließe.

### Wenige Rechte in Microsoft 365

Die Anwendung, die das Relay in Entra ID anlegt, hat keine API-Berechtigungen. Ihre Rechte bekommt sie über Exchange-RBAC für Anwendungen:

- **Application Mail.Send:** Senden über die freigegebenen Postfächer.
- **Application Mail.ReadWrite:** nur, wenn Sie große Mails über 3 MB erlauben. Große Mails legt das Relay als Entwurf an und lädt die Anhänge blockweise hoch.

Beide Rollen gelten nur für die Postfächer einer Sicherheitsgruppe, wenn Sie eine Gruppe wählen. Tenant-weite Rechte, etwa zum Lesen aller Benutzer, braucht das Relay nicht. Die Verwaltung prüft das regelmäßig und warnt, falls die Anwendung doch solche Rechte bekommt.

### Kein auslesbares Geheimnis

- **Zertifikat statt Kennwort:** Das Relay meldet sich mit einem Zertifikat an. Dessen Schlüssel ist nicht exportierbar. Der Assistent legt es im Zertifikatspeicher des Dienstkontos ab. Das PowerShell-Skript legt es im Computerspeicher (LocalMachine\My) ab und erlaubt nur Administratoren und dem Dienst, den Schlüssel zu verwenden. Die Konfiguration enthält nur den Fingerabdruck.
- **Geschütztes Datenverzeichnis:** Auf %ProgramData%\Fluctus\SmtpForM365 haben nur SYSTEM, Administratoren und der Dienst Zugriff. Die Verwaltung prüft das laufend.
- **Eigenes Dienstkonto:** Der Dienst läuft nicht als LocalSystem, sondern unter einem virtuellen Konto mit wenigen Rechten.

### Kontrollierter Empfang

- Nur freigegebene IP-Adressen und Netze dürfen einliefern. Ohne Eintrag nimmt das Relay von niemandem Mails an.
- Optional legen Sie fest, welche Absenderadressen oder Domains erlaubt sind. Das Relay prüft den SMTP-Umschlag und die Kopfzeile From. Eine Mail mit mehr als einem Absender in From weist es ab.
- Die Verwaltung lauscht nur auf localhost und verlangt eine Windows-Anmeldung.

### Keine Verbindungen außer zu Microsoft 365

Das Relay sendet keine Telemetrie, lädt nichts nach und aktualisiert sich nicht selbst. Als Adressen für die Anmeldung und für Microsoft Graph (AuthorityHost, GraphBaseUrl in der Konfiguration) nimmt es nur Endpunkte von Microsoft an, etwa login.microsoftonline.com und graph.microsoft.com. Updates installieren Sie bewusst, siehe Kapitel „Betrieb“. Jedes Paket wird nachvollziehbar aus dem öffentlichen Quellcode gebaut und vor der Veröffentlichung automatisch auf einem frischen Windows installiert und geprüft.

## Installation

### Paket herunterladen und prüfen

Laden Sie aus dem Release das MSI-Paket FluSmtpForM365-Version.msi und die Datei SHA256SUMS.txt. Vergleichen Sie die Prüfsumme, bevor Sie installieren:

```
Get-FileHash .\FluSmtpForM365-<Version>.msi -Algorithm SHA256
```

Der angezeigte Wert muss mit der Zeile in SHA256SUMS.txt übereinstimmen.

Hinweis: Solange das Paket nicht signiert ist, zeigt Windows SmartScreen beim Doppelklick „Unbekannter Herausgeber“. Prüfen Sie dann die Prüfsumme und wählen Sie „Weitere Informationen“ und „Trotzdem ausführen“.

### Installieren

Starten Sie das MSI per Doppelklick und folgen Sie dem Installationsprogramm. Für die Softwareverteilung geht es auch unbeaufsichtigt:

```
msiexec /i FluSmtpForM365-<Version>.msi /qn /l*v install.log
```

Soll eine AD-Gruppe die Verwaltung bedienen dürfen, geben Sie sie gleich mit (mehrere Gruppen durch Semikolon getrennt):

```
msiexec /i FluSmtpForM365-<Version>.msi /qn ADMINGROUPS="FIRMA\Relay-Admins"
```

### Was das Paket einrichtet

- Das Programm mit .NET-Laufzeit in %ProgramFiles%\Fluctus\SmtpForM365.
- Den Dienst FluSmtpForM365 unter dem virtuellen Konto NT SERVICE\FluSmtpForM365. Er startet automatisch (verzögert) und nach einem Absturz neu.
- Das Datenverzeichnis %ProgramData%\Fluctus\SmtpForM365 mit Zugriff nur für SYSTEM, Administratoren und den Dienst.
- Die lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“ für den Zugriff auf die Verwaltung.
- Eine Firewall-Regel für eingehendes SMTP. Welche Geräte wirklich einliefern dürfen, legen Sie in der Verwaltung fest.
- Den Eintrag „Fluctus SMTP for Microsoft 365 – Verwaltung“ im Startmenü.

Am Ende der Installation können Sie die Verwaltung direkt öffnen.

## Mit Microsoft 365 verbinden

Es gibt zwei Wege, die dasselbe einrichten: eine Anwendung ohne API-Berechtigungen, ein Anmeldezertifikat und die Rechte über Exchange-RBAC.

- **Assistent in der Verwaltung (empfohlen):** Sie melden sich einmal bei Microsoft an, den Rest erledigt das Relay. Auf dem Server sind keine PowerShell-Module nötig.
- **PowerShell-Skript:** für Server ohne Browser oder wenn Sie jeden Schritt selbst steuern möchten.

### Absender festlegen

Vorher entscheiden Sie, über welche Postfächer das Relay senden darf:

| Auswahl | Wann sinnvoll | Was das Relay darf |
|---|---|---|
| Vorhandene Gruppe | Sie haben bereits eine E-Mail-aktivierte Sicherheitsgruppe mit den Absenderpostfächern. | Senden nur über die Postfächer der Gruppe |
| Neue Gruppe anlegen | Sie möchten die Absender jetzt festlegen. Der Assistent legt die Gruppe an und trägt die Postfächer ein. | Senden nur über die Postfächer der Gruppe |
| Alle Postfächer | Viele Geräte mit wechselnden Absendern, eine Gruppe wäre aufwendig zu pflegen. | Senden über jedes Postfach im Mandanten |

Wir empfehlen eine Gruppe. Neue Absender nehmen Sie später einfach in die Gruppe auf.

Achtung: Mit „Alle Postfächer“ könnte jedes freigegebene Gerät im Namen jedes Postfachs schreiben, etwa der Geschäftsführung. Tragen Sie in diesem Fall unter „Einstellungen“ die erlaubten Absender ein, zum Beispiel @firma.de. Die Verwaltung warnt, solange keine Absenderregel gesetzt ist. Mit großen Mails darf das Relay zusätzlich alle Postfächer lesen und ändern.

### Einrichten mit dem Assistenten

1. Öffnen Sie auf dem Server die Verwaltung über das Startmenü oder unter http://localhost:9025 und wählen Sie den Reiter „Microsoft 365“.
2. Wählen Sie die Absender wie oben beschrieben.
3. Senden Geräte auch im Namen von Verteilerlisten oder mit Adressen ohne eigenes Postfach, tragen Sie ein Versandpostfach ein und darunter die Verteilerlisten, für die es „Senden als“ bekommen soll. Mehr dazu im Abschnitt „Verteilerlisten, Aliase und Adressen ohne Postfach“.
4. Schalten Sie „Große Mails erlauben“ nur ein, wenn Geräte Mails über 3 MB senden, etwa große Scans.
5. Lassen Sie „Einrichtungs-App danach aus dem Mandanten entfernen“ eingeschaltet.
6. Klicken Sie auf „Bei Microsoft 365 anmelden und einrichten“ und melden Sie sich mit einem Globalen Administrator an.
7. Beim ersten Mal fragt Microsoft nach der Zustimmung für die Einrichtungs-App „Fluctus SMTP – Einrichtung“ des verifizierten Herausgebers Fluctus IT GmbH. Stimmen Sie im Namen Ihrer Organisation zu.

Danach richtet das Relay alles ein und zeigt jeden Schritt an:

| Schritt | Was passiert |
|---|---|
| Anmeldezertifikat | neues Zertifikat mit nicht exportierbarem Schlüssel im Speicher des Dienstkontos, zwei Jahre gültig |
| Anwendung in Entra ID | Anwendung „Fluctus SMTP for Microsoft 365 (Servername)“ mit dem Zertifikat, ohne API-Berechtigungen |
| Unternehmensanwendung | Dienstprinzipal der Anwendung |
| Absendergruppe | vorhandene Gruppe prüfen oder neue Gruppe anlegen, entfällt bei „Alle Postfächer“ |
| Rechte über Exchange-RBAC | Verwaltungsbereich für die Gruppe und die Rollen Application Mail.Send und gegebenenfalls Application Mail.ReadWrite; Rollen, die nicht mehr passen, werden entfernt |
| Versandpostfach und „Senden als“ | Versandpostfach prüfen, in die Absendergruppe aufnehmen und ihm „Senden als“ für die angegebenen Verteilerlisten geben; entfällt ohne Versandpostfach |
| Konfiguration speichern | Mandant, Anwendung und Zertifikat eintragen, große Mails ein- oder ausschalten |
| Einrichtungs-App entfernen | die Einrichtungs-App aus dem Mandanten löschen, ihre Zustimmung erlischt |
| Anmeldung des Relays prüfen | das Relay meldet sich mit dem Zertifikat an und prüft seine Rechte |

Hinweis: Exchange übernimmt neue RBAC-Rechte mit Verzögerung, meist innerhalb von 30 Minuten, spätestens nach zwei Stunden. Bis dahin kann eine Testmail mit „Zugriff verweigert“ scheitern. Senden Sie sie dann später unter „Warteschlange“ erneut.

### Welche Berechtigungen die Einrichtungs-App anfragt

Der Zustimmungsdialog von Microsoft nennt drei Berechtigungen. Sie gelten nur für die Einrichtung:

| Berechtigung im Dialog | Wofür sie gebraucht wird |
|---|---|
| Exchange-Konfiguration verwalten | Absendergruppe prüfen oder anlegen, Verwaltungsbereich und RBAC-Rollen vergeben, „Senden als“ für das Versandpostfach erteilen |
| Read and write applications | die Relay-Anwendung in Entra ID anlegen und ihr Zertifikat hinterlegen |
| Anmelden und Benutzerprofil lesen | die Anmeldung selbst |

Die Rechte sind delegiert: Die App kann nur, was das angemeldete Administratorkonto ohnehin darf, und nur, solange es angemeldet ist. Die Anmeldedaten liegen nur im Arbeitsspeicher und werden nach dem Lauf verworfen. Am Ende löscht der Assistent die App wieder aus Ihrem Mandanten. Das Relay selbst bekommt keine dieser Berechtigungen.

### Nach der Einrichtung: Einrichtung ändern und Zertifikat erneuern

Ist das Relay verbunden, zeigt der Reiter „Microsoft 365“ die Karte „Verbunden mit Microsoft 365“ mit Mandant, Anwendung, Gültigkeit des Zertifikats, Absendern und Rechten. Dort gibt es zwei Aktionen:

- **Einrichtung ändern:** Das Formular öffnet sich mit den eingerichteten Werten. So wechseln Sie etwa von einer Gruppe zu allen Postfächern oder schalten große Mails ein und aus. Der Lauf ergänzt, was fehlt, und entfernt Rechte, die nicht mehr gebraucht werden.
- **Zertifikat erneuern:** Das Relay erzeugt nur ein neues Anmeldezertifikat. Absender und Rechte bleiben unverändert.

Beides braucht eine erneute Anmeldung bei Microsoft.

### Einrichten mit dem PowerShell-Skript

Das Skript Install-FluSmtpForM365.ps1 liegt nach der Installation in %ProgramFiles%\Fluctus\SmtpForM365\Tools. Sie brauchen:

- PowerShell 5.1 oder 7, als Administrator gestartet
- die Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications und ExchangeOnlineManagement
- ein Konto mit den Rollen Anwendungsadministrator und Exchange-Administrator
- eine E-Mail-aktivierte Sicherheitsgruppe mit den Absenderpostfächern, zum Beispiel relay-absender@firma.de

```
& "$env:ProgramFiles\Fluctus\SmtpForM365\Tools\Install-FluSmtpForM365.ps1" -Microsoft365Only `
    -TenantId firma.onmicrosoft.com `
    -SenderGroup relay-absender@firma.de `
    -AllowList 192.168.10.25, 192.168.20.0/24
```

Weitere Schalter:

- **-AllowLargeMessages:** vergibt zusätzlich Mail.ReadWrite und schaltet große Mails ein.
- **-AllMailboxes:** gibt statt einer Gruppe alle Postfächer frei.
- **-RenewCertificate:** erzeugt ein neues Anmeldezertifikat.

## Erste Schritte nach der Einrichtung

1. Tragen Sie unter „Einstellungen“ im Bereich „Wer darf einliefern?“ die IP-Adressen oder Netze Ihrer Geräte ein.
2. Tragen Sie die erlaubten Absender ein, zum Beispiel einzelne Adressen wie scanner@firma.de oder eine Domain wie @firma.de.
3. Senden Sie unter „Übersicht“ eine Testmail. Als Absender muss ein Postfach angegeben sein, das das Relay nutzen darf.
4. Schalten Sie bei Bedarf die Benachrichtigung bei Fehlern ein.
5. Stellen Sie die Geräte auf das Relay um, wie im nächsten Kapitel beschrieben.

## Geräte anbinden

Stellen Sie in jedem Gerät oder Programm Folgendes ein:

| Einstellung | Wert |
|---|---|
| SMTP-Server | Name oder IP-Adresse des Relay-Servers |
| Port | 25 oder der in der Verwaltung eingestellte Port |
| Anmeldung | keine (Benutzername und Kennwort leer lassen) |
| Verschlüsselung | keine, oder STARTTLS, wenn Sie es in der Verwaltung eingeschaltet haben |
| Absenderadresse | ein Postfach, das das Relay nutzen darf, zum Beispiel scanner@firma.de |

Das Relay sendet über das Postfach, das als Absender angegeben ist. Für Absender ohne eigenes Postfach lesen Sie den nächsten Abschnitt.

Hinweis: Maßgeblich für die Empfänger ist der SMTP-Umschlag. Empfänger in Bcc werden korrekt übernommen. Adressen, die nur in den Kopfzeilen stehen, bekommen keine Kopie.

### Verteilerlisten, Aliase und Adressen ohne Postfach

Viele Geräte und Programme senden mit einer Adresse, die kein eigenes Postfach ist, etwa info@firma.de als Verteilerliste oder apps@firma.de ohne jeden Empfänger in Exchange. Microsoft 365 sendet aber immer über ein Postfach. So kommen solche Mails trotzdem an:

| Absender | Beispiel | Was zu tun ist |
|---|---|---|
| Benutzerpostfach oder freigegebenes Postfach | vertrieb@firma.de | Nichts weiter. Das Postfach muss in der Absendergruppe sein. |
| Alias eines Postfachs | noreply@firma.de als weitere Adresse von relay@firma.de | Postfach-Zuordnung noreply@firma.de = relay@firma.de anlegen. Damit Empfänger die Aliasadresse sehen, in Exchange Online Set-OrganizationConfig -SendFromAliasEnabled $true setzen. |
| Verteilerliste oder E-Mail-aktivierte Gruppe | info@firma.de | Versandpostfach eintragen und ihm „Senden als“ für die Liste geben. Empfänger sehen die Liste als Absender. |
| Adresse ohne Empfänger in Exchange | apps@firma.de | Am besten ein freigegebenes Postfach mit dieser Adresse anlegen; es braucht keine Lizenz. Sonst „Absender umschreiben“ einschalten. |

**Versandpostfach:** Ein freigegebenes Postfach, zum Beispiel relay@firma.de, über das das Relay sendet, wenn der Absender selbst nicht senden kann. Sie tragen es im Assistenten oder unter „Einstellungen“ im Bereich „Wer darf einliefern?“ ein. Der Assistent nimmt es in die Absendergruppe auf, damit das Relay darüber senden darf. Mit dem PowerShell-Skript nehmen Sie es selbst in die Gruppe auf.

**„Senden als“:** Damit das Versandpostfach im Namen einer Verteilerliste senden darf, braucht es das Recht „Senden als“. Der Assistent erteilt es für die Adressen, die Sie unter dem Versandpostfach eintragen. Von Hand geht es in der Exchange-Online-PowerShell:

```
Add-RecipientPermission -Identity info@firma.de -Trustee relay@firma.de -AccessRights SendAs
```

Exchange übernimmt das Recht nach bis zu einer Stunde.

**So geht das Relay vor:** Es versucht zuerst das Postfach des Absenders. Meldet Microsoft 365, dass es dieses Postfach nicht gibt oder dass es nicht senden darf, versucht es das Versandpostfach im Namen des Absenders. Ist „Absender umschreiben“ eingeschaltet und klappt auch das nicht, geht die Mail mit dem Versandpostfach als Absender hinaus. Der Anzeigename lautet dann zum Beispiel „Anwendung (apps@firma.de)“, Antworten gehen an den ursprünglichen Absender. Welcher Weg funktioniert hat, merkt sich das Relay eine Stunde lang, damit nicht jede Mail alle Wege durchprobiert.

Hinweis: Schalten Sie „Absender umschreiben“ nur ein, wenn es für eine Adresse kein Postfach geben soll. Ein freigegebenes Postfach mit der richtigen Adresse ist für Empfänger die klarere Lösung.

## Die Verwaltung

Die Verwaltung öffnen Sie auf dem Server über das Startmenü oder unter http://localhost:9025. Sie ist von anderen Rechnern aus nicht erreichbar.

### Übersicht

Die Übersicht zeigt auf einen Blick:

- Mails, die seit dem Start gesendet wurden, in der Warteschlange liegen oder fehlgeschlagen sind, und abgewiesene Verbindungen.
- Den Zustand von SMTP-Empfang, Verbindung zu Microsoft 365 und Anmeldezertifikat.
- **Prüfungen:** laufende Sicherheitsprüfungen, etwa der Rechte auf dem Datenverzeichnis, der Absenderregel und der Rechte der Anwendung. Einen Fehler zeigen sie unter anderem, wenn das Datenverzeichnis einem anderen Konto gehört als SYSTEM, den Administratoren oder dem Dienst, und wenn Web:AdminGroups die Verwaltung für praktisch alle Benutzer freigibt, etwa für Domänen-Benutzer.
- **Verbindung und Versand:** „Verbindung testen“ meldet sich bei Microsoft 365 an und zeigt die Rechte der Anwendung. „Testmail senden“ schickt eine Mail über ein Postfach Ihrer Wahl.

### Microsoft 365

Hier richten Sie die Verbindung ein oder ändern sie, siehe Kapitel „Mit Microsoft 365 verbinden“.

### Einstellungen

| Bereich | Was Sie einstellen |
|---|---|
| SMTP-Dienst | Bindungsadresse, Port, Servername und STARTTLS mit dem Fingerabdruck eines Serverzertifikats aus dem Computerspeicher |
| Wer darf einliefern? | IP-Freigaben (einzelne Adressen oder Netze in CIDR-Schreibweise), erlaubte Absender, Postfach-Zuordnungen, Versandpostfach und „Absender umschreiben“ |
| Microsoft 365 | Mandanten-ID, Anwendungs-ID und Zertifikat-Fingerabdruck; diese Werte setzt normalerweise der Assistent |
| Größe und Wiederholung | große Mails, Höchstgröße, wie lange das Relay eine Zustellung wiederholt und wie viele Mails es gleichzeitig zustellt |
| Aufbewahrung | wie lange Protokolldateien und fehlgeschlagene Mails aufbewahrt werden |
| Bei Fehlern informieren | Benachrichtigung per Mail bei endgültig fehlgeschlagener Zustellung und vor Ablauf des Zertifikats |

Mit „Speichern“ übernimmt das Relay die Änderungen sofort, mit „Verwerfen“ laden Sie den gespeicherten Stand neu.

Hinweis: Der Schalter „Große Mails erlauben“ unter „Einstellungen“ ändert keine Rechte in Microsoft 365. Das Recht Mail.ReadWrite vergibt oder entfernt der Assistent über „Einrichtung ändern“.

### Warteschlange

- **Ausstehend:** Mails, die gerade zugestellt werden oder auf den nächsten Versuch warten, mit Anzahl der Versuche und dem letzten Fehler.
- **Fehlgeschlagen:** Mails, die nicht zugestellt werden konnten, mit dem Grund. Mit „Erneut senden“ stellen Sie sie noch einmal zu, etwa nachdem Sie ein Recht ergänzt haben. Mit „Löschen“ entfernen Sie sie.

Benachrichtigungen des Relays laufen ebenfalls über die Warteschlange. Sie nehmen dieselben Wege wie andere Mails, werden bei Störungen wiederholt und erscheinen hier. Eine Mail, die gerade zugestellt wird, lässt sich weder löschen noch erneut senden. Warten Sie, bis der Versuch abgeschlossen ist.

### Protokoll

Das Protokoll zeigt die aktuellen Einträge des Dienstes. Mit „Nur Warnungen und Fehler“ blenden Sie den Normalbetrieb aus.

## Zugriff auf die Verwaltung

Die Verwaltung öffnen dürfen:

| Wer | Hinweis |
|---|---|
| lokale Administratoren | nur mit erhöhten Rechten; starten Sie den Browser wegen der Benutzerkontensteuerung „Als Administrator“ |
| lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“ | legt das Paket an; Mitglieder pflegt ein lokaler Administrator |
| freigegebene Gruppen, etwa aus dem Active Directory | bei der Installation mit ADMINGROUPS oder in der Datei appsettings.local.json |

Eine AD-Gruppe geben Sie nachträglich in %ProgramData%\Fluctus\SmtpForM365\appsettings.local.json frei und starten danach den Dienst neu:

```
{ "Web": { "AdminGroups": [ "FIRMA\\Relay-Admins" ] } }
```

- Geben Sie Gruppen immer mit Domäne oder als SID an. Namen ohne Domäne werden ignoriert.
- Die Freigabe ist bewusst nicht über die Oberfläche änderbar.
- Wer Mitglieder einer freigegebenen Gruppe eintragen darf, hat damit Zugriff auf die Verwaltung. Prüfen Sie deshalb, wer die Gruppe verwalten darf.
- Neue Gruppenmitgliedschaften wirken erst nach einer neuen Windows-Anmeldung. Auf einem Terminalserver reicht Trennen nicht, bitte abmelden.

Hat ein Konto keinen Zugriff, zeigt die Verwaltung, welches Konto angemeldet ist, welche Gruppen zählen und ob nur die Erhöhung fehlt.

## Betrieb

### Updates

Installieren Sie das neue MSI einfach über die vorhandene Version, per Doppelklick oder über die Softwareverteilung. Konfiguration, Warteschlange und eigene Startparameter bleiben erhalten. Mails, die während des kurzen Neustarts ankommen, puffern die Geräte und senden sie erneut.

Neue Versionen erscheinen regelmäßig, auch automatisch, sobald es Sicherheitsupdates für die enthaltenen Komponenten oder die .NET-Laufzeit gibt. Da das Relay sich bewusst nicht selbst aktualisiert, sollten Sie neue Releases zeitnah einspielen.

### Anmeldezertifikat

Das Anmeldezertifikat gilt zwei Jahre. Die Verwaltung warnt 30 Tage vorher, auf Wunsch auch per Mail. Erneuern Sie es im Reiter „Microsoft 365“ mit „Zertifikat erneuern“. Das alte Zertifikat entfernt das Relay danach selbst.

### Protokolle und Aufbewahrung

Das Relay schreibt jeden Tag eine Protokolldatei in %ProgramData%\Fluctus\SmtpForM365\logs. Warnungen und Fehler stehen zusätzlich in der Windows-Ereignisanzeige unter „Anwendung“ mit der Quelle FluSmtpForM365.

Alte Dateien löscht das Relay selbst, alle sechs Stunden und sofort, wenn Sie einen kürzeren Zeitraum speichern:

| Was | Standard | Einstellbar |
|---|---|---|
| Protokolldateien | 30 Tage | 1 bis 3650 Tage |
| Fehlgeschlagene Mails | 14 Tage | 1 bis 365 Tage |

### Datensicherung und Umzug

Die Einstellungen liegen in %ProgramData%\Fluctus\SmtpForM365\config.json, eigene Startparameter in appsettings.local.json. Sichern Sie beide Dateien mit der üblichen Serversicherung. Beim Speichern bleibt der vorige Stand der Einstellungen als config.json.bak erhalten.

Das Anmeldezertifikat lässt sich bewusst nicht exportieren. Nach einem Umzug auf einen neuen Server installieren Sie das Paket, übernehmen bei Bedarf die beiden Dateien und führen den Assistenten erneut aus. Er legt ein neues Zertifikat an und hinterlegt es in Microsoft 365.

### Eigene Startparameter

Einstellungen, die vor dem Start feststehen müssen, tragen Sie in %ProgramData%\Fluctus\SmtpForM365\appsettings.local.json ein, etwa einen anderen Port für die Verwaltung. Die Datei bleibt bei Updates erhalten. Starten Sie den Dienst nach einer Änderung neu.

```
{ "Web": { "Port": 9030 } }
```

## Fehlerbehebung

| Meldung oder Beobachtung | Ursache | Abhilfe |
|---|---|---|
| Das Gerät bekommt 554 oder die Verbindung wird sofort getrennt. | Die IP-Adresse des Geräts ist nicht freigegeben. | Adresse oder Netz unter „Einstellungen“ bei den IP-Freigaben eintragen. |
| Das Gerät bekommt 550, Absender nicht erlaubt. | Die Absenderadresse im SMTP-Umschlag oder in der Kopfzeile From passt zu keiner Absenderregel. | Adresse oder Domain bei den erlaubten Absendern ergänzen. |
| Das Gerät bekommt 550, mehrere Absender. | Die Kopfzeile From enthält mehr als eine Adresse, oder es gibt mehrere From-Zeilen. | Im Gerät genau eine Absenderadresse eintragen. |
| Das Gerät meldet, die Mail sei zu groß (552). | Die Mail ist größer als erlaubt. | Große Mails über „Einrichtung ändern“ erlauben und die Höchstgröße anpassen. |
| Das Gerät bekommt 554, zu viele Empfänger. | Die Mail hat mehr als 500 Empfänger. Mehr nimmt Microsoft 365 je Mail nicht an. | Die Mail im Gerät auf mehrere Mails aufteilen oder eine Verteilerliste als Empfänger nutzen. |
| Die Übersicht meldet, config.json konnte nicht gelesen werden. | Die Datei wurde von Hand geändert und ist beschädigt. Das Relay startet mit Standardwerten und nimmt keine Mails an. Die beschädigte Datei liegt als Kopie config.json.defekt-Datum daneben. | Die Datei aus config.json.bak oder der Sicherung zurückholen und den Dienst neu starten. Oder die Einstellungen in der Verwaltung neu eintragen. |
| Die Übersicht meldet einen ungültigen Wert in config.json. | Ein von Hand eingetragener Wert liegt außerhalb des erlaubten Bereichs, etwa eine Freigabe für alle Adressen (/0). | Das Relay ersetzt nur diesen Wert durch einen sicheren. Den Wert in der Verwaltung korrigieren und speichern. |
| Absender kann nicht senden (ErrorInvalidUser) | Die Absenderadresse ist kein Postfach, etwa eine Verteilerliste, ein Alias oder eine nicht vorhandene Adresse. | Je nach Art der Adresse Versandpostfach eintragen, Postfach-Zuordnung anlegen oder ein freigegebenes Postfach einrichten, siehe „Verteilerlisten, Aliase und Adressen ohne Postfach“. Die Meldung nennt den passenden Schritt. |
| Absender kann nicht senden (ErrorSendAsDenied) | Das Versandpostfach hat noch kein „Senden als“ für die Verteilerliste, oder Exchange hat das Recht noch nicht übernommen. | „Senden als“ im Assistenten oder mit Add-RecipientPermission erteilen. Bis zu einer Stunde warten, dann unter „Warteschlange“ erneut senden. |
| Zugriff verweigert (ErrorAccessDenied) | Das Postfach liegt nicht in der Absendergruppe, oder Exchange hat neue Rechte noch nicht übernommen. | Postfach in die Gruppe aufnehmen. Nach einer Änderung bis zu zwei Stunden warten, dann unter „Warteschlange“ erneut senden. |
| Microsoft 365: Nicht eingerichtet | Die Verbindung wurde noch nicht eingerichtet oder die Werte fehlen. | Im Reiter „Microsoft 365“ die Verbindung einrichten. |
| Die Konfiguration wurde inzwischen geändert. | Das Formular war geöffnet, während sich die Konfiguration geändert hat, etwa durch den Assistenten. | „Neu laden“ wählen und die Änderung noch einmal eintragen. |
| Der Assistent meldet beim Anlegen der Anwendung „Keine Berechtigung“. | Dem angemeldeten Konto fehlt die nötige Rolle. | Mit einem Globalen Administrator anmelden. |
| Der Assistent ist nicht verfügbar. | Dem Paket fehlt die Kennung der Einrichtungs-App, etwa bei einem eigenen Build. | Ein offizielles Release verwenden oder das PowerShell-Skript nutzen. |
| Die Verwaltung zeigt „Kein Zugriff“. | Das Konto ist in keiner freigegebenen Gruppe, oder der Browser läuft ohne erhöhte Rechte. | Browser „Als Administrator“ starten oder das Konto in die Gruppe aufnehmen und neu anmelden. |
| Das Anmeldezertifikat läuft bald ab. | Das Zertifikat ist fast zwei Jahre alt. | Im Reiter „Microsoft 365“ „Zertifikat erneuern“ wählen. |

Hilft das nicht weiter, schauen Sie im Reiter „Protokoll“ mit „Nur Warnungen und Fehler“ nach. Die Meldungen nennen in der Regel die Ursache und den nächsten Schritt.

## Deinstallation

Deinstallieren Sie „Fluctus SMTP for Microsoft 365“ unter „Einstellungen“, „Apps“, „Installierte Apps“ oder per Befehl:

```
msiexec /x FluSmtpForM365-<Version>.msi /qn
```

Das entfernt Programm, Dienst, Firewall-Regel und lokale Gruppe. Erhalten bleiben:

- das Datenverzeichnis %ProgramData%\Fluctus\SmtpForM365 mit Konfiguration, Warteschlange und Protokollen,
- die Anwendung „Fluctus SMTP for Microsoft 365 (Servername)“ in Entra ID,
- der Verwaltungsbereich und die RBAC-Rollen in Exchange Online.

Brauchen Sie das Relay nicht mehr, löschen Sie das Datenverzeichnis sowie die Anwendung in Entra ID und die Rollenzuweisungen in Exchange Online.

## Anhang

**Dateien und Verzeichnisse**

| Pfad | Inhalt |
|---|---|
| %ProgramFiles%\Fluctus\SmtpForM365 | Programm und .NET-Laufzeit |
| %ProgramFiles%\Fluctus\SmtpForM365\Tools | PowerShell-Skript für Einrichtung und Zertifikatserneuerung |
| %ProgramData%\Fluctus\SmtpForM365\config.json | Einstellungen |
| %ProgramData%\Fluctus\SmtpForM365\appsettings.local.json | eigene Startparameter, etwa Port der Verwaltung und freigegebene Gruppen |
| %ProgramData%\Fluctus\SmtpForM365\queue | Warteschlange |
| %ProgramData%\Fluctus\SmtpForM365\failed | fehlgeschlagene Mails |
| %ProgramData%\Fluctus\SmtpForM365\logs | Protokolldateien |

**Ports und Verbindungen**

| Richtung | Port | Zweck |
|---|---|---|
| eingehend aus dem Netz | 25 (einstellbar) | SMTP von den Geräten |
| nur lokal | 9025 (einstellbar) | Verwaltung |
| ausgehend | 443 | Microsoft 365: Anmeldung, Microsoft Graph und für die Einrichtung Exchange Online |

**Lizenz und Unterstützung**

Fluctus SMTP for Microsoft 365 ist Open Source unter der Apache License 2.0. Fehlerberichte und Verbesserungsvorschläge nehmen wir gern über GitHub entgegen. Sicherheitslücken melden Sie bitte nicht öffentlich, sondern wie in der Datei SECURITY.md im Repository beschrieben.

Sie möchten Unterstützung bei Einrichtung oder Betrieb? Sprechen Sie uns an: Fluctus IT GmbH, Telefon +49 40 999996-400, info@fluctus-it.com, www.fluctus-it.com.

Microsoft, Microsoft 365, Exchange Online und Entra ID sind Marken der Microsoft-Unternehmensgruppe. Dieses Projekt steht in keiner Verbindung zu Microsoft.
