# ADR-017: Persistente Log-Historie und Incident-Snapshots für die Web-UI

| | |
|---|---|
| **Status** | Proposed |
| **Datum** | 2026-11-29 |
| **Bereich** | Logging, Diagnose, Web-UI, Deployment |

## Kontext

Der Log-Viewer der Web-UI liest heute ausschließlich den In-Memory-Ringpuffer
([LogEndpoints.cs:36](../../src/ComfoBox.Gateway/Api/LogEndpoints.cs#L36)).
Nach einem Neustart ist er leer. Genau dann braucht der Benutzer die Logs aber:
Wenn die BACnet-Verbindung verloren ging und erst durch einen Container-Neustart
wiederhergestellt werden konnte, ist der Vorfall sonst nicht mehr nachvollziehbar.

Die Datei-Sink schreibt bereits strukturierte JSONL-Dateien, täglich rollierend
und standardmäßig 14 Dateien aufbewahrt
([Program.cs:72](../../src/ComfoBox.Gateway/Program.cs#L72)). Sie ist also
vorhanden – aber für den Benutzer nicht erreichbar, außer über SSH,
`docker logs` oder den NAS-Dateibrowser.

Dazu kommen zwei Probleme:

1. **Der Ringpuffer ist zu klein für einen Vorfall.** Jedes fehlgeschlagene Item
   schreibt eine Warnung. Bei 127 Items und einem 60-s-Zyklus sind 1000 Einträge
   nach wenigen Minuten erreicht; der Beginn des Vorfalls ist überschrieben.
2. **Die Log-Ablage ist nicht überall persistent.** Im HA-Add-on schreibt der
   Gateway nach `/var/log/comfobox`, das nicht unter `/data` liegt
   ([Dockerfile](../../src/ComfoBox.Gateway/Dockerfile),
   [AddOnOptionsProvider.cs:189](../../src/ComfoBox.Gateway/Configuration/AddOnOptionsProvider.cs#L189)).
   Nach einem Add-on-Neustart sind die Dateien weg. Bei `docker run` ohne
   Bind-Mount ist nur `/var/lib/comfobox` ein Volume.

Die Bus-Ereignisse des MS/TP-Rings sind ebenfalls flüchtig: `MstpEventRecorder`
hält 512 Ereignisse im Speicher, und der Start einer Bus-Analyse löscht sie
sogar ([BacnetBusAnalyzer.cs:127](../../src/ComfoBox.Gateway/Bacnet/BacnetBusAnalyzer.cs#L127)).
Nach einem Neustart gibt es keine Rohspur des Busverhaltens.

Die Anforderung lautet deshalb: **Die letzten 24 Stunden müssen nach einem
Neustart in der Web-UI lesbar sein, ohne SSH und ohne NAS-Dateibrowser.**

## Entscheidung

### E1 – Die Datei-Sink ist die Quelle der Wahrheit

Es wird **keine** Datenbank und kein externer Log-Server eingeführt. Die
vorhandenen JSONL-Dateien bleiben das Speicherformat. Der In-Memory-Ringpuffer
bleibt für den Live-Tail und die aktuelle Sitzung.

| Aspekt | Entscheidung |
|---|---|
| Format | JSONL, ein Serilog-Ereignis pro Zeile (`RenderedCompactJsonFormatter`) |
| Rotation | täglich; zusätzlich Größenlimit (50 MB) mit `rollOnFileSizeLimit` |
| Aufbewahrung | `Logging:RetainedFileCount`, Default 14, **Minimum 2** |
| Garantie | mindestens **24 h** (zwei tägliche Dateien) |
| Ablage | auf einem **persistenten Volume**; HA-Add-on und Docker-Default unter dem Datenverzeichnis, Compose/SPK mit ihrem persistenten Pfad |
| Lesen | `FileShare.ReadWrite + FileShare.Delete` |
| Secret-Redaktion | beim Lesen und beim Export, nicht erst in der UI |

### E2 – Persistente Ablage in allen Betriebsarten

| Betriebsart | Zielpfad | Umsetzung |
|---|---|---|
| Docker Compose | `./logs` → `/var/log/comfobox` (Bind-Mount) oder ein Pfad unter dem Datenverzeichnis | `COMFOBOX_Logging__Directory` |
| HA-Add-on | `/data/logs` | `AddOnOptionsProvider` setzt den Schlüssel, sobald `options.json` existiert |
| Synology SPK | `${VAR_DIR}/logs` | bleibt |
| Docker `run` | `/var/lib/comfobox/logs` | Dockerfile-Default; `/var/lib/comfobox` ist Volume |

Das HA-Add-on darf `Logging:Directory` nicht dem Benutzer überlassen. Der
Supervisor garantiert `/data`; `/var/log` ist flüchtig. Die Doku des Add-ons
wird entsprechend korrigiert.

### E3 – History-API mit Redaktion und Grenzen

Neue Route `GET /api/diagnostics/logs/history`:

| Parameter | Bedeutung |
|---|---|
| `from`/`to` | Zeitfenster (Default: letzte 24 h) |
| `level`, `source`, `search` | Filter wie beim Ringpuffer |
| `limit` | 200 (Default), maximal 2000 |
| `order` | `asc`/`desc` |

Die Antwort ist ein Objekt mit `entries`, `truncated`, `oldestAvailable`,
`newestAvailable` und `scannedFiles`. Der Reader:

- akzeptiert nur Dateien, die exakt `gateway-YYYYMMDD.jsonl` heißen,
- liest mit `FileShare.ReadWrite + FileShare.Delete`,
- überspringt kaputte Zeilen und zählt sie,
- respektiert ein Zeitbudget (5 s) und setzt dann `truncated = true`,
- redigiert Meldung, Exception und Properties über `SecretRedactor`,
- gibt **niemals** Rohdateien über die API aus.

### E4 – Die UI bietet zwei Modi

Der Log-Viewer bekommt einen Umschalter:

| Modus | Quelle | Verhalten |
|---|---|---|
| **Sitzung** | Ringpuffer | Live-Tail per SSE, Standard |
| **Persistiert (24 h)** | JSONL-Dateien | historische Liste, kein SSE, Zeitraum-Filter |

Ist der Ringpuffer nach einem Neustart leer, wechselt die UI automatisch in den
persistierten Modus und zeigt einen Hinweis. Ein Banner nennt den tatsächlich
verfügbaren Zeitraum.

### E5 – Incidents und Bus-Metriken

Neben den Logs werden zwei kompakte Artefakte geschrieben:

1. **Bus-Metriken:** ein zweiter, nicht rücksetzbarer `IMstpObserver` sammelt
   Token-, Poll-For-Master-, `SoleMaster`- und Frame-Zähler. Ein
   Hintergrunddienst schreibt **einmal pro Minute** eine Delta-Zeile nach
   `{DataDirectory}/bacnet/metrics-YYYYMMDD.jsonl` (Aufbewahrung 3 Tage).
2. **Incident-Snapshot:** bei `Online → Backoff`, `Degraded → Backoff`,
   `Backoff → Online` und manuellen Aktionen entsteht eine JSON-Datei unter
   `{DataDirectory}/incidents/` mit Zustand, Ursache, Zählern, den letzten 512
   Bus-Ereignissen und den letzten 50 Fehlern (Aufbewahrung 30 Tage / 20 Dateien).

Das Schreiben läuft asynchron über einen `Channel`; der Transport-Thread wartet
nie auf Datei-I/O. Der Start einer Bus-Analyse löscht die Historie **nicht**
mehr: die Analyse markiert einen Startpunkt und filtert die Ereignisse danach.

### E6 – Log-Disziplin

Persistente Logs sind nur nützlich, wenn sie nicht in Minuten überlaufen:

- Der **erste** Fehler eines Items in einer Episode wird als `Warning` geloggt;
  weitere Fehler desselben Items nur als `Debug` mit Zähler.
- Am Ende einer Episode gibt es **eine** Zusammenfassung.
- Pro Zyklus höchstens eine Fehlerzeile, nicht eine pro Item.
- `ErrorCollector` dedupliziert gleiche `source` + `code` innerhalb von 60 s.
- Keine Secrets in Logs, History-Antworten oder im Export.

### E7 – Diagnose-Export

`GET /api/diagnostics/export?hours=24` (Administrator) liefert ein ZIP mit:

- `manifest.json`, `status.json`, `health.json`, `errors.json`,
- `config.redacted.json` (ohne Passwort-Hashes, Tokens, Broker-Passwörter),
- `logs/history-24h.jsonl` (redigiert),
- `bacnet/metrics-24h.jsonl` und `bacnet/incidents/*.json`,
- `README.txt`.

Maximale Größe 50 MB; wird sie überschritten, werden die ältesten Zeilen
weggelassen und `manifest.truncated = true` gesetzt. Der Export wird gestreamt,
nicht vollständig im Speicher gepuffert.

## Alternativen

| Option | Bewertung | Verworfen, weil |
|---|---|---|
| **JSONL-Dateien über eine History-API lesen** ✅ | keine neue Abhängigkeit, vorhandene Daten, 24 h+ | – |
| Ringpuffer vergrößern | einfach | flüchtig; nach Neustart weiterhin leer; Speicherbedarf wächst |
| Ringpuffer bei jedem Eintrag auf Platte spiegeln | persistent | doppelte Schreiblast, Race auf der Datei, kein Mehrwert gegenüber Serilog |
| SQLite-Datenbank | mächtig | neue Abhängigkeit, Migration, Vakuum, Backups; für 24 h Logs überdimensioniert |
| Loki/Seq/Elastic | komfortabel | externer Dienst, Netzwerk, Betriebsaufwand; widerspricht dem Ein-Container-Prinzip |
| Rohdateien über HTTP ausliefern | wenig Code | Datei-I/O pro Request, Format-Coupling, ungefilterte Secrets |
| Nur `docker logs` empfehlen | kein Code | Add-on/SPK-Nutzer haben keinen Zugriff; nicht im UI |
| Bus-Ereignisse gar nicht persistieren | weniger Aufwand | genau die Rohspur fehlt, die den Fehler erklärt |

## Konsequenzen

### Positiv

- Nach einem Neustart sind die letzten 24 h in der UI lesbar – ohne SSH.
- Die Logs sind in allen vier Betriebsarten persistent.
- Incidents und Bus-Metriken machen den nächsten Ausfall analysierbar.
- Keine neue Datenbank, kein externer Dienst, kein zusätzlicher Container.
- Der Export ist ein einziges Artefakt für Support und Fehlersuche.
- Die Redaktion verhindert, dass Secrets über die History-API oder den Export
  abfließen.

### Negativ

- Die Datei-Sink ist nun Teil des API-Vertrags; Formatänderungen müssen
  rückwärtskompatibel sein.
- Der History-Reader muss mit großen Dateien, Rotation und parallelem Schreiben
  umgehen (Zeitbudget, `FileShare`).
- Zusätzlicher Speicherbedarf: bis zu 14 Logdateien, 3 Tage Metriken und
  20 Incidents.
- Ohne Log-Disziplin (E6) helfen auch 14 Tage nichts – die Dateien wären zu
  groß und unübersichtlich.

### Neutral

- Der Ringpuffer bleibt bei 1000 Einträgen; die Historie kommt aus den Dateien.
- Die Logs liegen unter dem Datenverzeichnis; das vereinfacht Backups, ändert
  aber den gewohnten Pfad `/var/log/comfobox` in einigen Betriebsarten.
- Der History-Reader ist read-only; Löschen ist nur über die Datei-Rotation
  bzw. einen separaten Administrator-Endpunkt möglich.

## Verwandte Dokumente

- [bacnet-resilienz-und-diagnose.md](../02-modernisierung/bacnet-resilienz-und-diagnose.md) – vollständige Spec
- [ADR-011](adr-011-logging-serilog-und-ringbuffer.md) – Serilog und Ringpuffer
- [ADR-016](adr-016-bacnet-busruhe-und-backoff.md) – Busruhe und Backoff
- [logging.md](../02-modernisierung/logging.md) – Logging-Spec
- [health-und-status.md](../02-modernisierung/health-und-status.md) – Status und Fehler
- [konfiguration-und-secrets.md](../03-deployment/konfiguration-und-secrets.md) – Ablage und Secrets
