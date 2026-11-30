# ADR-016: BACnet-Verbindungszustand – Busruhe, gestaffelter Backoff und manuelles Aussetzen

| | |
|---|---|
| **Status** | Accepted – **P0 und P1 umgesetzt** (2026-11-30). P2/P3 (persistente Log-Historie, Incidents, Diagnose-Export) folgen mit [ADR-017](adr-017-persistente-log-historie.md). |
| **Datum** | 2026-11-29 |
| **Bereich** | BACnet, Gateway, Web-UI, Betrieb |

## Kontext

Zwei Ausfälle zeigten dasselbe Bild: Die BACnet-Verbindung ging verloren und
konnte erst durch einen Container-Neustart wiederhergestellt werden. Gleichzeitig
versuchte die Wandsteuereinheit am MS/TP-Bus wiederholt, den Ring neu aufzubauen –
es sah aus, als würden sich Gateway und Wandsteuereinheit gegenseitig stören.
Die Änderung der MSTP-Adresse von 3 auf 4 beseitigte das Problem nicht.

Die Analyse des Ist-Zustands
([bacnet-resilienz-und-diagnose.md](../02-modernisierung/bacnet-resilienz-und-diagnose.md))
fand mehrere strukturelle Ursachen:

1. Der Reconnect-Backoff wird bereits beim **Öffnen des Ports** zurückgesetzt,
   nicht erst nach einem nachweislich funktionierenden Bus
   ([BacnetMstpTransport.cs:350](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L350)).
   Bei vorhandenem Adapter und totem Bus öffnet der Gateway deshalb alle 5 s neu.
2. Während der Trennung werden weiterhin Frames in die Sende-Queue gelegt
   ([BacnetMstpTransport.cs:249](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L249)).
   Nach dem Reconnect geht ein Schwall veralteter Anfragen auf den Bus.
3. Das Polling kennt keinen Verbindungszustand und läuft mit 127 Items weiter
   ([BacnetPollingService.cs:184](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L184)).
4. Der Health-Status wird am Ende jedes Zyklus auf „healthy" gesetzt – auch wenn
   kein einziges Item gelesen werden konnte
   ([BacnetPollingService.cs:186](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L186)).
5. Der Button „BACnet neu verbinden" sendet nur ein `WhoIs`; er baut den Port
   nicht neu auf und setzt den Backoff nicht zurück
   ([ServiceControlActions.cs:45](../../src/ComfoBox.Gateway/Api/ServiceControlActions.cs#L45)).
6. Es gibt keine Möglichkeit, BACnet **auszusetzen**, um die Wandsteuereinheit
   ohne den Gateway zu testen.

Der MS/TP-Ring ist ein geteiltes Medium. Der Gateway ist ein zweiter Master
neben der Wandsteuereinheit. Ein Master, der alle 5 s neu startet und dabei
Token-Ring-Verkehr erzeugt, kann den Ring der anderen Station stören. Die
Zeitkonstanten des Zustandsautomaten (`TNoToken`, `TUsageTimeout`, …) sind
normgerecht und sollen **nicht** verändert werden. Die Ursache liegt im
Verbindungsmanagement, nicht im Protokoll.

## Entscheidung

### E1 – Ein expliziter Verbindungszustand

Der Gateway führt genau einen Zustand:

```text
Disabled → Connecting → Online ↔ Degraded → Backoff → Connecting …
```

`Backoff` und `Faulted` bedeuten: Port geschlossen, keine Anwendungsframes.
`Faulted` ist die Eskalationsstufe von `Backoff` nach mehreren Fehlversuchen;
der nächste Versuch erfolgt im maximalen Abstand. `Online` bedeutet: mindestens
ein bestätigter Buszugriff innerhalb des Zeitfensters. `IsConnected` wird daraus
abgeleitet und nicht mehr pro Item gesetzt.

### E2 – Backoff mit stabilem Reset

Der Reconnect-Abstand wächst exponentiell mit Jitter:

```text
5 s → 10 s → 20 s → 40 s → 80 s → 160 s → 300 s (Cap)
```

Der Zähler wird **nur** zurückgesetzt, wenn der Bus mindestens 300 s
ununterbrochen `Online` war und in dieser Zeit mehrere bestätigte Zugriffe
erfolgreich waren. Ein kurzer Erfolg direkt nach dem Öffnen zählt nicht.
Ein manueller Neustart setzt den Zähler sofort auf 0.

### E3 – Busruhe

Außerhalb von `Connecting` und `Online` verlässt kein Anwendungsframe den
Prozess:

- `SendAsync` prüft den Zustand und lehnt sonst sofort ab.
- `ClosePort` leert die Sende-Queue und beendet offene Sends.
- `BacnetClient` wiederholt einen abgelehnten Send **nicht**.
- Das Polling wartet ereignisbasiert auf `Online` und bricht einen laufenden
  Zyklus beim Zustandswechsel ab.

Nach dem Öffnen des Ports wird eine **Probe** durchgeführt (`WhoIs` plus eine
bestätigte `ReadProperty`). Erst danach ist der Zustand `Online`. Ein
Probe-Timeout schließt den Port und führt in den Backoff.

### E4 – Manuelles Aussetzen und Einschalten

BACnet lässt sich aus der Web-UI und über REST aussetzen, einschalten und neu
starten:

| Aktion | Wirkung |
|---|---|
| `disable` | Port zu, Polling aus, Queue leer, Werte `stale`, Zustand `Disabled` |
| `enable` | Zustand `Connecting`, Backoff 0, sofortige Probe |
| `restart` | Port neu aufbauen, Backoff 0, sofortige Probe |

Der Zustand wird in `config.json` unter `Bacnet:Enabled` persistiert und
überlebt einen Neustart. Ein Wartungsschalter, der sich nach einem
Container-Neustart selbst wieder einschaltet, wäre eine Falle.

Alle steuernden Endpunkte verlangen **Administratorrechte**. Das gilt auch für
die bestehenden Reconnect-Endpunkte und die Bus-Analyse.

### E5 – Ehrlicher Health- und Status-Begriff

- `Online` + kürzlicher Erfolg → `online`.
- `Degraded`/`Backoff`/`Faulted` → `degraded` (der Prozess lebt).
- `Disabled` → `degraded` mit der Meldung „BACnet ist ausgesetzt (Wartung)".
- `offline` bleibt dem Prozessausfall/LWT vorbehalten.

`Status/Bacnet` wird additiv um `enabled`, `state`, `since`, `lastSuccessAt`,
`nextRetryAt`, `retryAttempt`, `lastErrorMessage`, `thisStation`, `maxMaster`,
`txFrames`, `rxFrames` erweitert. `ComfoBox/Connected` bleibt der MQTT-LWT und
wird **nicht** für BACnet umgedeutet.

### E6 – MSTP-Parameter prüfen, nicht automatisch ändern

- `ThisStation` darf nicht gleich `DeviceId` sein (sonst kollidiert der Gateway
  mit der ComfoBox-MAC).
- `MaxMaster` muss mindestens `ThisStation` und `DeviceId` abdecken.
- `MaxMaster = 127` bleibt zulässig, wird aber bei wenigen beobachteten
  Stationen als mögliche Ursache für einen langsamen Ring **angezeigt**.
- Ein Adresskonflikt wird als **Hinweis** angezeigt, nicht automatisch
  korrigiert. Alle Master müssen denselben `MaxMaster` verwenden; ein
  automatisches Umstellen könnte den Ring der Wandsteuereinheit brechen.

## Alternativen

| Option | Bewertung | Verworfen, weil |
|---|---|---|
| **Zustandsautomat + Busruhe + Backoff-Reset** ✅ | behebt die Ursache, ist testbar | – |
| Nur den Reconnect-Button reparieren | wenig Aufwand | löst weder Daueröffnen noch Frame-Schwall noch Polling-Flut |
| Nur die Adresse ändern | kein Code | die Adresse war nicht die einzige Ursache; `MaxMaster`/Ring bleiben |
| Festes 30-s-Intervall | einfach | kein schneller erster Versuch, kein Schutz vor Dauerfehlern |
| Port dauerhaft offen lassen, aber nicht senden | kein Reopen | ein offener Port ohne Zustandsautomat ist nicht beherrschbar; Adapter liefert weiter Daten |
| Prozess-Watchdog/Container-Restart | kein Code | behebt nichts, kostet Diagnose und Verfügbarkeit |
| `MaxMaster` automatisch aus `StationsSeen` setzen | bequem | kann andere Master aus dem Ring werfen; alle Master müssen übereinstimmen |
| BACnet-Verbindung in einen eigenen Container auslagern | Isolation | zusätzliche Komplexität, kein Nutzen für ein Gerät |

## Konsequenzen

### Positiv

- Ein Verbindungsverlust heilt ohne Prozess-Neustart.
- Der Gateway „funkt" nicht mehr in den Ring, wenn er nicht verbunden ist.
- Die Wandsteuereinheit kann ungestört arbeiten; der Test „Gateway aus" ist
  ein Klick.
- Health und Home Assistant zeigen den echten Zustand.
- Die Ursachensuche wird durch Zustand, Retry-Zähler und Busruhe-Metriken
  nachvollziehbar.
- Die MS/TP-Zeitkonstanten bleiben unverändert.

### Negativ

- Mehr Zustand und mehr Code im Transport und im Polling.
- Ein zusätzlicher Probe-Schritt verlängert den Verbindungsaufbau um bis zu
  20 s – das ist der Preis für „nicht blind senden".
- `Bacnet:Enabled` ist eine neue persistente Einstellung; sie muss in Doku,
  Setup und UI erklärt werden.
- Ein ausgesetztes BACnet liefert keine frischen Werte; die UI muss das
  deutlich zeigen, sonst wirken veraltete Werte wie echte Werte.

### Neutral

- `MaxMaster=127` bleibt der Default; die Empfehlung, ihn zu senken, ist eine
  Betriebsentscheidung.
- Die bestehenden Reconnect-Endpunkte bleiben als Alias erhalten, verlangen
  aber jetzt Administratorrechte.

## Verwandte Dokumente

- [bacnet-resilienz-und-diagnose.md](../02-modernisierung/bacnet-resilienz-und-diagnose.md) – vollständige Spec
- [ADR-017](adr-017-persistente-log-historie.md) – persistente Logs und Incidents
- [bacnet-portierung.md](../02-modernisierung/bacnet-portierung.md) – Protokollstack
- [health-und-status.md](../02-modernisierung/health-und-status.md) – Zustandsmodell
- [mqtt-kompatibilitaet.md](../04-migration/mqtt-kompatibilitaet.md) – Topic-Vertrag
