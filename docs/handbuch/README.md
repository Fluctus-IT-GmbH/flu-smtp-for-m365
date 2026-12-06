# Handbuch

`Handbuch.md` ist die Quelle des Handbuchs für Anwender. Jedes Release enthält daraus
`Fluctus-SMTP-for-Microsoft-365-Handbuch.pdf` im Corporate Design der Fluctus IT GmbH.

Die PDF-Datei wird nicht im Workflow erzeugt, weil dafür die Word-Vorlagen der Fluctus IT GmbH nötig sind.
Nach einer Änderung an `Handbuch.md` bitte die PDF-Datei neu erzeugen und mit einchecken:

1. `Handbuch.md` mit `fx_docx.py umsetzen … --vorlage dokument --feld "Dokumentart=Handbuch"
   --feld "Untertitel=Installation, Einrichtung und Betrieb"` aus dem Fluctus-Corporate-Design auf die
   Dokumentvorlage legen.
2. Die erzeugte `.docx` in Word als PDF speichern. Nummerierte Listen beginnen je Abschnitt bei 1, das erledigt `fx_docx.py`.

Beispielwerte im Handbuch sind immer Platzhalter (`firma.de`, `FIRMA\Relay-Admins`, `192.168.10.25`).
