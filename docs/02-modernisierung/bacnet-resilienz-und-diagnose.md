# BACnet-Resilienz, Bus-Stilllegung und persistente Diagnose

> **Anlass:** Zwei Ausfälle, nach denen die BACnet-Verbindung erst durch einen
> Container-Neustart wiederhergestellt werden konnte. Im selben Zeitraum versuchte
> die Wandsteuereinheit ebenfalls wiederholt, den Bus neu aufzubauen – es sah aus,
> als würden sich beide Teilnehmer gegenseitig stören. Nach dem Neustart war der
> Log-Ringpuffer leer; die Ursache ließ sich nicht mehr nachvollziehen.
>
> Dieses Dokument analysiert den Ist-Zustand, benennt die wahrscheinlichen Ursachen
> und spezifiziert die Gegenmaßnahmen: **Busruhe bei Verbindungsverlust**,
> **gestaffelter Reconnect**, **manuelles Aussetzen von BACnet**, **persistente
> Log-Historie** und **belastbare Diagnose-Artefakte**.

Die zugehörigen Entscheidungen stehen in
[ADR-016](../05-entscheidungen/adr-016-bacnet-busruhe-und-backoff.md) und
[ADR-017](../05-entscheidungen/adr-017-persistente-log-historie.md).

---

## 1. Ziel und Abgrenzung

### 1.1 Ziele

| # | Ziel | Messbar |
|---|---|---|
| 1 | Ein Verbindungsverlust heilt **ohne Prozess-Neustart** | USB-Adapter 10 min ziehen → nach dem Einstecken ist der Bus innerhalb von `MaxDelay + ProbeTimeout` wieder `online` |
| 2 | Zwischen zwei Reconnect-Versuchen ist der Bus **still** | `txFrames` steigt im Zustand `backoff`/`disabled` nicht |
| 3 | Der Gateway **verdrängt die Wandsteuereinheit nicht** | MS/TP-Metriken zeigen Token-Umlauf; kein wiederholtes `SoleMaster` ohne Not |
| 4 | BACnet lässt sich aus der UI **aussetzen und wieder einschalten** | Button, Status, Persistenz über Neustart |
| 5 | Logs der **letzten 24 h** sind nach einem Neustart in der UI lesbar | Log-Viewer zeigt persistierte Einträge vor dem Neustart |
| 6 | Ein Vorfall hinterlässt **verwertbare Artefakte** | Incident-JSON + Bus-Metriken + Export-ZIP |

### 1.2 Nicht in Scope

- Neuschreiben des BACnet-Codecs oder Ändern der MS/TP-Zeitkonstanten
  (`TNoToken`, `TUsageTimeout`, `TFrameAbort`, …). Diese Werte sind Teil des
  Busverhaltens und bleiben unverändert.
- Änderungen an den 127 bestehenden MQTT-Topics, Payloads oder Enum-Namen.
- Ein externer Log-Server (Loki, Seq, Elastic) oder eine Datenbank.
- Automatisches Umnummerieren von MSTP-Adressen. Der Gateway **schlägt vor**,
  er ändert nicht selbst.
- Ein zweiter Prozess/Container nur für BACnet.

---

## 2. Ist-Zustand: Was der Code heute tut

### 2.1 Reconnect und Backoff

Der Transport öffnet den Port, startet den MS/TP-Zustandsautomaten und wartet,
bis dieser wegen eines Portfehlers endet. Danach schließt er den Port und wartet
mit exponentiellem Backoff:

```text
5 s → 10 s → 20 s → 30 s (Deckel)
```

Die Wartezeit kann durch einen manuellen Neuaufbau abgekürzt werden
([BacnetMstpTransport.cs:331](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L331),
[BacnetMstpOptions.cs:54](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpOptions.cs#L54)).

**Kernproblem:** Der Backoff wird **beim erfolgreichen Öffnen des Ports**
zurückgesetzt – nicht erst, wenn der Bus nachweislich funktioniert:

```csharp
port.Open();
// …
backoff = _options.ReconnectDelay;   // ← passiert vor jedem Beweis
```

Siehe [BacnetMstpTransport.cs:350](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L350).
Ist der USB-Adapter vorhanden, der Bus aber tot (Kabel, Wandsteuereinheit,
Adresskonflikt), öffnet der Gateway deshalb **alle 5 Sekunden** erneut und startet
jedes Mal einen neuen MS/TP-Ring. Das ist genau das Verhalten, das die
Wandsteuereinheit als „der Gateway funkt dazwischen" wahrnimmt.

`IsConnected` des Transports bedeutet heute nur „der Port ist offen"
([BacnetMstpTransport.cs:127](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L127)) –
nicht „die ComfoBox antwortet".

### 2.2 Was während der Trennung passiert

Der Gateway pollt weiter, obwohl kein Port offen ist. Jeder Leseversuch läuft durch
`BacnetClient.SendAndWaitAsync` und landet in
`BacnetMstpTransport.SendAsync`. Dort wird der Frame **bedingungslos** in die
Warteschlange gelegt:

```csharp
_sendQueue.Enqueue(outbound);
```

Siehe [BacnetMstpTransport.cs:249](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L249).
Das hat drei Folgen:

1. **Stau:** Während der Trennung sammeln sich Frames. Nach dem Reconnect sendet
   der Zustandsautomat sie alle – mit veralteten Werten und teilweise längst
   abgelaufener Gültigkeit. Der Bus bekommt einen Schwall statt einer sauberen
   Verbindungsaufnahme.
2. **Leck:** Bei `waitForTransmission: false` (z. B. `WhoIs`) kehrt `SendAsync`
   vor dem `finally` zurück; der Frame bleibt dauerhaft in `_outstanding`
   ([BacnetMstpTransport.cs:249](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L249)).
3. **Falsches „gesendet":** Der Zustandsautomat setzt `Sent` auch dann auf
   `true`, wenn `_port.Write` eine Ausnahme geworfen hat
   ([MstpStateMachine.cs:681](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L681),
   [MstpStateMachine.cs:687](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L687)).
   Ein Schreibfehler wird so als Erfolg gemeldet; der Fehler fällt erst beim
   Timeout auf.

### 2.3 Polling und Health

`BacnetPollingService` startet den Client einmal, sendet ein `WhoIs` und läuft
danach in einer Schleife. Es gibt **keine** Prüfung, ob der Bus gerade
verbunden ist:

```csharp
await _device.ReadItemsAsync(items, stoppingToken);
_health.ReportHealthy("Bacnet", "Der BACnet-Bus ist erreichbar.");
```

Siehe [BacnetPollingService.cs:184](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L184)
und [BacnetPollingService.cs:186](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L186).

Ein einzelner Lesefehler wird in `BacnetDevice.ReadItemAsync` abgefangen und in
`false` umgewandelt. Der Zyklus läuft weiter, und am Ende wird **„healthy"**
gemeldet – auch dann, wenn **kein einziges** Item gelesen werden konnte. Der
Fehlerzustand ist damit für Home Assistant und die UI unsichtbar.

Zusätzlich ist `IsConnected` nur ein flatternder Einzelwert:
`MarkFailed` setzt ihn bei **jedem** Item-Fehler auf `false`, `MarkConnected` beim
nächsten Erfolg wieder auf `true`
([BacnetDevice.cs:158](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L158),
[BacnetDevice.cs:547](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L547),
[BacnetDevice.cs:556](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L556)).
Bei 127 Items kann der Status im Sekundentakt springen.

**Timeout-Mismatch:** `ReadItemAsync` setzt ein äußeres Zeitfenster von
`ItemTimeout` (Standard 3000 ms) und bricht damit den Lesevorgang ab
([BacnetDevice.cs:377](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L377)).
`BacnetClient` würde bei `Retries = 3` bis zu drei Versuche machen, bekommt aber
durch das äußere Timeout nur einen. `Retries` wirkt bei Reads damit praktisch
nicht – bei Writes dagegen schon. Das ist inkonsistent und macht die
Buslast schwer vorhersagbar.

### 2.4 Manuelle Steuerung

Es gibt heute zwei Buttons (Dashboard): „Gateway neu starten" und
„BACnet neu verbinden". Der BACnet-Button sendet **nur ein `WhoIs`**:

```csharp
await client.WhoIsAsync(cancellationToken: cancellationToken);
```

Siehe [ServiceControlActions.cs:45](../../src/ComfoBox.Gateway/Api/ServiceControlActions.cs#L45).
Er schließt den Port nicht, setzt den Backoff nicht zurück und startet den
Zustandsautomaten nicht neu. Hängt der Transport in einer Reconnect-Schleife,
bewirkt der Button **nichts** – es bleibt nur der Container-Neustart.

Ein Aussetzen/Einschalten gibt es nicht. Die steuernden Endpunkte
(`/api/service/reconnect/*`, `/api/diagnostics/bacnet/observe`,
`DELETE /api/diagnostics/logs`) prüfen nur, ob **irgendein** gültiges
Zugangsmittel vorliegt – nicht, ob es ein Administrator ist
([ServiceControlActions.cs:32](../../src/ComfoBox.Gateway/Api/ServiceControlActions.cs#L32),
[BacnetDiagnosticsEndpoints.cs:43](../../src/ComfoBox.Gateway/Api/BacnetDiagnosticsEndpoints.cs#L43),
[LogEndpoints.cs:138](../../src/ComfoBox.Gateway/Api/LogEndpoints.cs#L138)).

### 2.5 Logs

Serilog schreibt bereits strukturierte JSONL-Dateien, täglich rollierend und
standardmäßig 14 Dateien aufbewahrt:

```csharp
.WriteTo.File(
    new RenderedCompactJsonFormatter(),
    path: Path.Combine(logDirectory, "gateway-.jsonl"),
    rollingInterval: RollingInterval.Day,
    retainedFileCountLimit: loggingOptions.RetainedFileCount,
    shared: true)
```

Siehe [Program.cs:72](../../src/ComfoBox.Gateway/Program.cs#L72).

Der Log-Viewer der UI liest aber **ausschließlich** den In-Memory-Ringpuffer
([LogEndpoints.cs:36](../../src/ComfoBox.Gateway/Api/LogEndpoints.cs#L36)).
Nach einem Neustart ist er leer, obwohl die Dateien auf dem Volume liegen. Der
Benutzer kommt an die Dateien nur über SSH, `docker logs` oder den NAS-Dateibrowser.

Dazu kommen zwei Verschärfungen:

1. **Der Ringpuffer läuft schnell über.** Jedes fehlgeschlagene Item schreibt eine
   Warnung ([BacnetDevice.cs:455](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L455),
   [BacnetDevice.cs:471](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L471)).
   Bei 127 Items und einem 60-s-Zyklus sind 1000 Einträge nach wenigen Minuten
   erreicht – der **Beginn** des Vorfalls ist längst überschrieben.
2. **Die Bus-Ereignisse sind flüchtig.** `MstpEventRecorder` hält 512 Ereignisse
   im Speicher ([MstpEventRecorder.cs:45](../../src/ComfoBox.Bacnet/Bacnet/MstpEventRecorder.cs#L45)).
   Der Start einer Bus-Analyse **löscht** sie sogar
   ([BacnetBusAnalyzer.cs:127](../../src/ComfoBox.Gateway/Bacnet/BacnetBusAnalyzer.cs#L127)).
   Nach einem Neustart ist die einzige Rohspur weg.

### 2.6 Ablage der Logs je Betriebsart

| Betriebsart | Log-Verzeichnis | Persistent? | Beleg |
|---|---|---|---|
| Docker Compose | `./logs` → `/var/log/comfobox` | **ja**, Bind-Mount | [compose.yaml](../../deploy/compose/compose.yaml) |
| Synology SPK | `${VAR_DIR}/logs` | **ja**, `var` bleibt erhalten | `deploy/synology-spk/src/target/bin/common.sh` |
| Raspberry Pi / install.sh | `/var/lib/comfobox/logs` | **ja**, Datenverzeichnis | `deploy/pi/install.sh` |
| Home-Assistant-Add-on | `/var/log/comfobox` | **nein** – nicht unter `/data` | [Dockerfile](../../src/ComfoBox.Gateway/Dockerfile), [AddOnOptionsProvider.cs:189](../../src/ComfoBox.Gateway/Configuration/AddOnOptionsProvider.cs#L189) |
| `docker run` ohne Mount | `/var/log/comfobox` | **nein** – nur `/var/lib/comfobox` ist Volume | [Dockerfile](../../src/ComfoBox.Gateway/Dockerfile) |

Das HA-Add-on verspricht in seiner Doku, `/data` enthalte die Logs – das ist
heute **nicht** der Fall. Genau dort ist der Benutzer wahrscheinlich betroffen,
wenn „nach dem Neustart die Logs weg" sind.

### 2.7 Der MS/TP-Ring und die Wandsteuereinheit

Der Gateway ist ein **zweiter Master** auf dem MS/TP-Bus. Die Wandsteuereinheit
ist ein weiterer Master. Beide müssen sich den Token teilen. Der Zustandsautomat
verhält sich heute so:

- Kommt innerhalb von `TNoToken = 500 ms + 10 ms × ThisStation` kein Token,
  erzeugt der Gateway selbst einen neuen Token
  ([MstpStateMachine.cs:54](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L54),
  [MstpStateMachine.cs:309](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L309)).
- Findet er bei Poll-For-Master keinen Nachfolger, erklärt er sich zum
  **Sole Master** und sendet Tokens an sich selbst
  ([MstpStateMachine.cs:398](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L398),
  [MstpStateMachine.cs:403](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L403)).
- `MaxMaster` steht standardmäßig auf **127**
  ([BacnetMstpOptions.cs:22](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpOptions.cs#L22)),
  `MaxPoll` auf 50. Bei nur wenigen Stationen kann eine Nachfolgersuche bis zu
  `127 × 95 ms ≈ 12 s` dauern. In dieser Zeit bekommt die Wandsteuereinheit
  keinen Token und erklärt ihrerseits Tokenverlust.

Das ist **kein bewiesener** Fehler – die Zeitkonstanten sind normgerecht. Es ist
aber ein plausibler Mechanismus dafür, dass sich beide Master gegenseitig
„anstubsen". Die Adressänderung 3 → 4 beseitigt nur einen möglichen Konflikt;
sie ändert nichts an `MaxMaster`, an der Nachfolgersuche oder am Backoff.

### 2.8 Befunde

| ID | Befund | Schwere | Beleg |
|---|---|---|---|
| **B1** | Backoff wird beim Port-Öffnen zurückgesetzt, nicht nach stabilem Bus | **hoch** | [BacnetMstpTransport.cs:350](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L350) |
| **B2** | Frames werden ohne Verbindungsprüfung eingereiht und überleben die Trennung | **hoch** | [BacnetMstpTransport.cs:249](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L249) |
| **B3** | `waitForTransmission: false` lässt Frames in `_outstanding` zurück | mittel | [BacnetMstpTransport.cs:249](../../src/ComfoBox.Bacnet/Bacnet/BacnetMstpTransport.cs#L249) |
| **B4** | Polling läuft ohne Verbindungszustand weiter | **hoch** | [BacnetPollingService.cs:184](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L184) |
| **B5** | Health wird am Zyklusende „healthy" gemeldet, auch bei 0 erfolgreichen Reads | **hoch** | [BacnetPollingService.cs:186](../../src/ComfoBox.Gateway/Bacnet/BacnetPollingService.cs#L186) |
| **B6** | `IsConnected` flattert pro Item; kein echter Verbindungszustand | mittel | [BacnetDevice.cs:158](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L158) |
| **B7** | Reconnect-Button sendet nur `WhoIs`, baut nichts neu auf | **hoch** | [ServiceControlActions.cs:45](../../src/ComfoBox.Gateway/Api/ServiceControlActions.cs#L45) |
| **B8** | Kein Aussetzen/Einschalten von BACnet | **hoch** | – |
| **B9** | Log-Viewer liest nur den flüchtigen Ringpuffer | **hoch** | [LogEndpoints.cs:36](../../src/ComfoBox.Gateway/Api/LogEndpoints.cs#L36) |
| **B10** | HA-Add-on-Logs liegen nicht unter `/data` | **hoch** | [Dockerfile](../../src/ComfoBox.Gateway/Dockerfile) |
| **B11** | Warnung pro Item füllt den Ringpuffer in Minuten | mittel | [BacnetDevice.cs:455](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L455) |
| **B12** | `Retries` wirkt bei Reads wegen des äußeren Timeouts nicht | mittel | [BacnetDevice.cs:377](../../src/ComfoBox.Gateway/Bacnet/BacnetDevice.cs#L377) |
| **B13** | Steuernde Endpunkte verlangen kein Administratorrecht | **hoch** | [ServiceControlActions.cs:32](../../src/ComfoBox.Gateway/Api/ServiceControlActions.cs#L32) |
| **B14** | Keine Prüfung `MaxMaster >= ThisStation` / `ThisStation != DeviceId` | mittel | [BacnetOptions.cs:46](../../src/ComfoBox.Gateway/Configuration/BacnetOptions.cs#L46) |
| **B15** | `SendFrame` meldet Schreibfehler als Erfolg | mittel | [MstpStateMachine.cs:687](../../src/ComfoBox.Bacnet/Bacnet/MstpStateMachine.cs#L687) |
| **B16** | Bus-Analyse löscht die einzige Roh-Ereignisspur | mittel | [BacnetBusAnalyzer.cs:127](../../src/ComfoBox.Gateway/Bacnet/BacnetBusAnalyzer.cs#L127) |
| **B17** | `Status/Bacnet` meldet den Start-Port, nicht den zur Laufzeit aktiven Port | niedrig | [MqttStatusPublisher.cs:247](../../src/ComfoBox.Gateway/Mqtt/MqttStatusPublisher.cs#L247) |

---

## 3. Ursachenhypothesen

Die Hypothesen schließen sich nicht aus. Die neue Diagnose muss sie **belegen oder
widerlegen** – deshalb ist die persistente Spur Teil der Spec und nicht optional.

| # | Hypothese | Prüfung | Gegenmaßnahme |
|---|---|---|---|
| **H1** | Der Gateway öffnet den Port zu häufig neu und stört damit den Ring | Bus-Metriken: `ConnectAttempts`/`PortOpen`-Rate; `txFrames` im Backoff | B1: Backoff erst nach stabilem `Online` zurücksetzen; Busruhe |
| **H2** | Beim Reconnect wird ein Schwall alter Frames gesendet | Incident-Snapshot: Queue-Länge vor dem Schließen; `FrameSent`-Burst | B2/B3: Queue beim Schließen leeren; Frames verwerfen |
| **H3** | `MaxMaster=127` macht die Nachfolgersuche zu langsam; beide Master erklären Tokenverlust | Bus-Metriken: `PollForMaster`-Dauer, `SoleMaster`, `TokenReceived` | `MaxMaster` korrekt konfigurieren; Warnung in der UI; Bus-Scan |
| **H4** | Gleiche MSTP-Adresse oder Adresse = ComfoBox-MAC | `StationsSeen` enthält `ThisStation`; Adresstest mit ausgesetztem Gateway | Validierung; Adresskonflikt-Hinweis; Bus-Scan |
| **H5** | Der Fehler ist auf der Hardware-Seite (Adapter, Kabel, Terminierung, Spannung) | Incident-Snapshot: Portfehler, `ConnectionError`, `Read`-Fehler, Wiederholrate | Diagnose-Export; Betriebsanleitung; keine Code-Änderung |
| **H6** | Der Zustand ist nur unsichtbar, nicht neu: Health meldet „online", obwohl nichts geht | Health-/Status-Historie | B4/B5: Verbindungszustand + ehrliche Health-Meldung |

> **Wichtig für die Bewertung:** Ohne die neue persistente Spur lässt sich zwischen
> H1–H4 und H5 nicht unterscheiden. Der Benutzer hat heute nur die Wahl zwischen
> „Container neu starten" und „hoffen".

---

## 4. Anforderungen

| ID | Anforderung | Akzeptanzkriterium |
|---|---|---|
| **R1** | **Busruhe:** Außerhalb von `Connecting`/`Online` sendet der Gateway keine Anwendungsframes | Im Zustand `backoff`/`disabled` steigt `txFrames` über 10 min nicht; Queue ist leer |
| **R2** | **Gestaffelter Reconnect** | 5 s → 10 s → 20 s → 40 s → 80 s → 160 s → 300 s (Cap), mit Jitter; Reset erst nach 5 min stabilem `Online` |
| **R3** | **Expliziter Verbindungszustand** | `GET /api/status` liefert `enabled`, `state`, `since`, `lastSuccessAt`, `nextRetryAt`, `retryAttempt`, `lastError`, `lastErrorMessage` |
| **R4** | **Manuelles Aussetzen/Einschalten** | Buttons in der UI; `POST /api/service/bacnet/disable` und `…/enable`; Zustand überlebt Neustart |
| **R5** | **Persistente Log-Historie ≥ 24 h** | Nach Neustart zeigt die UI Einträge von vor dem Neustart; in allen vier Betriebsarten |
| **R6** | **Incident-Snapshots und Bus-Metriken** | Bei `Online → Backoff` entsteht eine JSON-Datei mit den letzten 512 Bus-Ereignissen; Metriken laufen minütlich |
| **R7** | **Diagnose-Export** | Ein ZIP mit Logs, Status, Incidents und redigierter Konfiguration |
| **R8** | **MSTP-Parameter prüfen** | `ThisStation != DeviceId`, `MaxMaster >= ThisStation`; Warnung bei unplausiblem `MaxMaster`; Adresskonflikt-Hinweis |
| **R9** | **Log-Disziplin** | Kein Log-Flood pro Item; keine Secrets in UI/Export; Wiederholungen werden zusammengefasst |
| **R10** | **Kompatibilität** | Alle 127 Topics + `/Set` + `/AsNumber` unverändert; `ComfoBox/Connected` bleibt MQTT-LWT; neue Felder sind additiv |

---

## 5. Soll-Design

### 5.1 Verbindungszustandsautomat

Ein einziger Zustand ersetzt die verstreuten Einzelwerte
(`IsConnected`, `LastError`, Port offen). Der Zustand wird von **einer** Stelle
geführt – nicht von jedem Item-Lesezugriff.

> **Verantwortlichkeit:** Ein `BacnetConnectionController` (Singleton im Gateway)
> führt Zustand, Versuchszähler, `nextRetryAt` und die Persistenz von
> `Bacnet:Enabled`. `BacnetPollingService` startet und stoppt den Client **nicht
> mehr selbst**; er wartet auf `ConnectionState == Online`. Der Transport meldet
> Portfehler über Ereignisse (er kennt das Gateway nicht); bestätigte Zugriffe
> meldet der `BacnetClient`/`BacnetDevice` an den Controller. Der Controller
> entscheidet über `Backoff`/`Online`.

```csharp
public enum BacnetConnectionState
{
    Disabled,    // bewusst ausgesetzt – Port zu, kein TX
    Connecting,  // Port offen, Ring wird aufgebaut, noch kein Beweis
    Online,      // mindestens ein gültiger Buszugriff innerhalb des Fensters
    Degraded,    // vereinzelte Fehler, aber kürzlich noch Erfolg
    Backoff,     // Port zu, Wartezeit läuft – kein TX
    Faulted      // wiederholt gescheitert; nächster Versuch im Maximalabstand
}
```

| Zustand | Port | TX | Polling | Bedeutung |
|---|---|---|---|---|
| `Disabled` | zu | **keiner** | gestoppt | Benutzer hat BACnet ausgesetzt |
| `Connecting` | offen | nur MS/TP-Ring + Probe | nein | Verbindung wird aufgebaut |
| `Online` | offen | ja | ja | Bus nachweislich erreichbar |
| `Degraded` | offen | ja | ja | einzelne Timeouts, aber letzter Erfolg < `BusSilenceTimeout` |
| `Backoff` | zu | **keiner** | gestoppt | Wartezeit vor dem nächsten Versuch |
| `Faulted` | zu | **keiner** | gestoppt | viele Fehlversuche; nächster Versuch bei `MaxDelay` |

**Übergänge:**

```text
Disabled --enable--> Connecting
Connecting --probe ok--> Online
Connecting --probe timeout--> Backoff
Online --port error / silence--> Backoff
Online --N Einzelfehler--> Degraded
Degraded --success--> Online
Degraded --silence--> Backoff
Backoff --delay elapsed--> Connecting
Backoff/Faulted --manual restart--> Connecting (Attempt = 0)
* --disable--> Disabled
```

`Faulted` ist kein Endzustand: der nächste Versuch erfolgt im maximalen Abstand.
Es ist die sichtbare Eskalation für die UI und für `Status/Bacnet`.

### 5.2 Backoff

| Versuch | Wartezeit (Basis) | Mit Jitter ±20 % |
|---|---|---|
| 1 | 5 s | 4–6 s |
| 2 | 10 s | 8–12 s |
| 3 | 20 s | 16–24 s |
| 4 | 40 s | 32–48 s |
| 5 | 80 s | 64–96 s |
| 6 | 160 s | 128–192 s |
| 7+ | **300 s** (Cap) | 240–360 s |

**Reset-Regel:** Der Versuchszähler wird **nur** zurückgesetzt, wenn der Zustand
mindestens `ResetAfterSeconds` (Standard **300 s**) ununterbrochen `Online` war
**und** in dieser Zeit mindestens fünf bestätigte Buszugriffe erfolgreich waren.
Ein kurzer Erfolg direkt nach dem Öffnen zählt nicht.

**Manueller Neustart** (`POST /api/service/bacnet/restart`) setzt den Zähler auf 0
und verbindet sofort. Ein Portwechsel aus der UI (`BacnetSerialManager.Apply`)
verhält sich genauso.

**Jitter** verhindert, dass Gateway und Wandsteuereinheit im Gleichtakt
kollidieren. Der Jitter wird mit `Random.Shared` gezogen; die konkrete Wartezeit
steht in `nextRetryAt`.

### 5.3 Busruhe

Die zentrale Regel:

> **Solange der Zustand nicht `Connecting` oder `Online` ist, verlässt kein
> Anwendungsframe den Prozess.**

Umsetzung:

1. `BacnetMstpTransport.SendAsync` prüft den Zustand **vor** dem Einreihen:
   - `Online` → erlaubt.
   - `Connecting` → **nur** die Probe (`WhoIs` + eine bestätigte
     `ReadProperty`); reguläre Poll- und Schreibzugriffe sind gesperrt.
   - `Disabled`, `Backoff`, `Faulted` → sofort `-Disconnected` zurückgeben,
     **nicht** einreihen.
2. `ClosePort` leert die Sende-Queue und beendet alle offenen
   `MstpOutboundFrame.Sent`-Tasks mit `TrySetCanceled`. Kein Frame überlebt
   einen Verbindungsabbruch.
3. `BacnetClient.SendAndWaitAsync` behandelt `-Disconnected` als **sofortigen
   Abbruch** – kein Retry, kein Warten auf ein Timeout.
4. `BacnetDevice` prüft vor jedem Item und vor jedem Schreibvorgang den Zustand.
   Ist er nicht `Online`, wird der Zyklus abgebrochen (nicht Item für Item
   weiterprobiert).
5. `BacnetPollingService` wartet auf ein **Ereignis** (`ConnectionStateChanged`),
   nicht auf einen 1-s-Poll. Im Zustand `Disabled`/`Backoff` wird nicht gepollt.
6. Beim Übergang nach `Backoff`/`Disabled` werden alle Cache-Werte **einmal**
   als `stale` markiert; nicht pro Item.

> **Warum der Port im Backoff geschlossen bleibt:** Ein offener Port ohne
> Zustandsautomat kann vom Adapter weiter Daten liefern; ein halb offener
> Zustand ist nicht beherrschbar. Geschlossen ist eindeutig – und die
> Wandsteuereinheit sieht keinen Teilnehmer, der nicht antwortet.

### 5.4 Probe: Wann ist der Bus „Online"?

Das Öffnen des Ports ist **kein** Beweis. Nach dem Öffnen läuft eine Probe:

1. Zustandsautomat starten (Token-Ring aufbauen).
2. Ein `WhoIs` senden.
3. Bis `ProbeTimeoutSeconds` (Standard **20 s**) auf eines warten:
   - ein `IAm` der ComfoBox, **oder**
   - eine erfolgreiche `ReadProperty`-Antwort auf ein bekanntes Item
     (z. B. das erste `Once`-Item).
4. Erfolg → `Online`; Timeout → Port schließen, `Backoff`.

Die Probe wird **einmal je Verbindungsversuch** gemacht – nicht während der
Wartezeit, nicht periodisch im Backoff. Ein `WhoIs` allein ist kein Beweis:
es ist unbestätigt und kann von keinem Gerät beantwortet werden.

### 5.5 Polling-Gate und Health

`BacnetPollingService` wird vom Verbindungszustand gesteuert:

```text
warte auf StateChanged
  ├─ Disabled  → warte weiter (kein CPU-Verbrauch)
  ├─ Backoff   → warte weiter
  ├─ Connecting→ warte weiter
  └─ Online    → Zyklus ausführen
       ├─ vor jedem Item: State == Online? sonst Zyklus abbrechen
       └─ nach dem Zyklus: Health aus Ergebnis, nicht aus „Zyklus zu Ende"
```

**Health-Bewertung:**

| Situation | Health | Meldung |
|---|---|---|
| `Online`, letzter erfolgreicher Read < 3 × Poll-Intervall | `online` | „Der BACnet-Bus ist erreichbar." |
| `Degraded` oder einzelne Timeouts | `degraded` | „N von M Items nicht lesbar; nächster Versuch …" |
| `Backoff`/`Faulted` | `degraded` | „BACnet nicht erreichbar; Reconnect in X s (Versuch Y)." |
| `Disabled` | `degraded` | „BACnet ist ausgesetzt (Wartung)." |
| Port nicht öffnbar | `degraded` | „Port … nicht öffnbar: …" |

`degraded` – nicht `offline`: der Gateway lebt, nur die Anlage ist nicht
erreichbar. `offline` bleibt dem Prozessausfall/LWT vorbehalten.

**Fehler-Episoden statt Item-Flut:**

- Der **erste** Fehler eines Items in einer Episode wird als `Warning` geloggt.
- Weitere Fehler desselben Items in derselben Episode: `Debug` + Zähler.
- Am Ende einer Episode (erster Erfolg oder Zustandswechsel): **eine**
  `Information`-Zusammenfassung („37 Items nach 412 s wieder erreichbar").
- Pro Zyklus höchstens **eine** Zusammenfassung, nicht eine Zeile pro Item.
- `ErrorCollector` dedupliziert gleiche `source` + `code` innerhalb von 60 s
  (Zähler im Detail, kein neuer Eintrag).

### 5.6 Manuelles Aussetzen und Einschalten

#### 5.6.1 Zustand und Persistenz

- Neue Option `Bacnet:Enabled` (Default `true`).
- Der Wert wird in `config.json` unter `Bacnet:Enabled` persistiert.
- **Aussetzen überlebt einen Neustart.** Ein Wartungsschalter, der sich nach
  einem Container-Neustart selbst wieder einschaltet, wäre eine Falle.
- Beim Aussetzen:
  1. Zustand `Disabled` setzen,
  2. Polling und alle laufenden Buszugriffe abbrechen,
  3. Port schließen,
  4. Sende-Queue leeren,
  5. Cache-Werte als `stale` markieren,
  6. Health auf `degraded` mit klarer Meldung,
  7. Audit-Log (Benutzer, Zeitpunkt, Aktion).
- Beim Einschalten:
  1. `Bacnet:Enabled = true` persistieren,
  2. Zustand `Connecting`, Versuchszähler 0,
  3. sofort verbinden (kein Backoff),
  4. Probe wie §5.4.

#### 5.6.2 API

| Methode | Route | Wirkung | Antwort |
|---|---|---|---|
| `POST` | `/api/service/bacnet/disable` | aussetzen | `200` + `BacnetStatusDto` |
| `POST` | `/api/service/bacnet/enable` | einschalten | `200` + `BacnetStatusDto` |
| `POST` | `/api/service/bacnet/restart` | Port neu aufbauen, Backoff zurücksetzen | `202` + `BacnetStatusDto` |
| `POST` | `/api/service/reconnect/bacnet` | **Alias** für `restart` (Kompatibilität) | `202` |
| `GET` | `/api/status` | liefert den vollständigen Zustand | `200` |

Alle steuernden Endpunkte sind **administratorpflichtig**
(`ApiAccessGuard.RequireAdmin`). Das gilt auch für die bestehenden
Reconnect-Endpunkte, `POST/DELETE /api/diagnostics/bacnet/observe` und
`DELETE /api/diagnostics/logs`.

#### 5.6.3 Verhalten bei ausgesetztem BACnet

| Bereich | Verhalten |
|---|---|
| Schreiben | `409 Conflict` mit `error = "bacnet_disabled"`; **kein** Schreibzähler-Verbrauch |
| Lesen | keine Buszugriffe; Werte bleiben mit `stale` markiert |
| MQTT | `Status/Bacnet.state = "disabled"`, `Status/Health = "degraded"`; `ComfoBox/Connected` bleibt unverändert (MQTT-LWT!) |
| HA | `bacnet_connected` = `off`, Entitäten mit `stale` werden `unavailable` |
| UI | Banner „BACnet ist ausgesetzt – die Anlage wird nicht gelesen."; Button „BACnet einschalten" |
| Diagnose | Bus-Analyse und passive Beobachtung bleiben möglichst verfügbar (siehe §5.7) |
| Neustart | Zustand bleibt `Disabled` |

### 5.7 MSTP-Parameter und Wandsteuereinheit

#### 5.7.1 Validierung

| Regel | Fehler |
|---|---|
| `ThisStation` ∈ 0…254, ungleich 255 | `ValidationException` beim Start |
| `ThisStation != DeviceId` | `ValidationException` (sonst kollidiert der Gateway mit der ComfoBox-MAC) |
| `MaxMaster >= ThisStation` | `ValidationException` |
| `MaxMaster >= DeviceId` | `ValidationException` |
| `MaxInfoFrames >= 1` | `ValidationException` |

Die Prüfungen laufen in `BacnetOptions`/`IValidateOptions` und werden im
Setup-Assistenten und in der Konfigurationsseite angezeigt.

#### 5.7.2 Hinweise für den Betreiber

- `MaxMaster` ist die **höchste MSTP-Adresse im Segment**, nicht „irgendein
  großer Wert". 127 ist zulässig, aber bei wenigen Stationen unnötig langsam.
- **Alle Master müssen denselben `MaxMaster` verwenden.** Wenn die
  Wandsteuereinheit fest auf 127 steht, darf der Gateway nicht einfach 4
  verwenden – sonst sind die Ring-Regeln unterschiedlich. Die UI zeigt deshalb
  eine Warnung, keinen automatischen Wert.
- `ThisStation` muss eindeutig sein. Ein Test: Gateway aussetzen, Bus-Analyse
  starten, `StationsSeen` beobachten. Erscheint die eigene Adresse, ist sie
  doppelt belegt.
- Abschlusswiderstand, A/B-Verdrahtung und gemeinsame Masse sind
  Hardware-Themen; die UI verlinkt bei Busfehlern auf die Benutzerdoku.

#### 5.7.3 Adresskonflikt-Hinweis

Der `MstpEventRecorder` sammelt `StationsSeen`. Die Diagnose zeigt einen
**Hinweis** (keine automatische Änderung), wenn:

- `StationsSeen` die eigene `ThisStation` enthält **und** der Adapter-Echo-Modus
  ausgeschaltet ist (`Bacnet:AdapterEcho = false`, Default), **oder**
- wiederholt `SoleMaster` auftritt, obwohl mindestens eine andere Station
  gesehen wurde.

Der Hinweis nennt die beobachteten Adressen und den Vorschlag, zuerst
`Bacnet:Enabled=false` zu testen.

### 5.8 Health, MQTT und Home Assistant

`GET /api/status` wird additiv erweitert:

```json
{
  "bacnet": {
    "connected": false,
    "enabled": false,
    "state": "disabled",
    "port": "/dev/ttyUSB0",
    "simulated": false,
    "thisStation": 4,
    "maxMaster": 127,
    "lastError": "disabled_by_user",
    "lastErrorMessage": "BACnet wurde über die Oberfläche ausgesetzt.",
    "lastSuccessAt": "2026-11-29T22:10:03Z",
    "changedAt": "2026-11-29T23:58:12Z",
    "nextRetryAt": null,
    "retryAttempt": 0,
    "txFrames": 184230,
    "rxFrames": 91234
  }
}
```

- `connected` = `state == Online` (nicht „Port offen").
- `lastError` bleibt der kurze Code des Altbestands (Kompatibilität).
- `lastErrorMessage` ist der menschenlesbare Text.
- `txFrames`/`rxFrames` sind monoton seit Prozessstart und dienen dem
  Busruhe-Test.
- `port` ist der **zur Laufzeit aktive** Port (`SerialPortSettings.PortName`),
  nicht der beim Start gebundene Optionswert (Befund B17).
- `ComfoBox/Status/Bacnet` erhält **dieselben** Felder als JSON (additiv).
- `ComfoBox/Connected` bleibt der MQTT-LWT (`1`/`0`). Es wird **nicht** auf `0`
  gesetzt, wenn BACnet ausgesetzt ist – sonst würde die HA-Integration den
  Broker für tot halten.
- `ComfoBox/Status/Health` wird bei `Disabled`/`Backoff` zu `degraded`.
- Bestehende HA-Felder (`connected`, `port`, `simulated`, `lastError`) bleiben
  unverändert lesbar.

### 5.9 Persistente Log-Historie

#### 5.9.1 Grundsatz

Die **Datei-Sink ist die Quelle der Wahrheit** für die Historie. Der
In-Memory-Ringpuffer bleibt für den Live-Tail und die aktuelle Sitzung. Es wird
**keine** Datenbank eingeführt.

| Aspekt | Entscheidung |
|---|---|
| Format | JSONL, ein Serilog-Ereignis pro Zeile (`RenderedCompactJsonFormatter`) |
| Rotation | täglich; zusätzlich Größenlimit (z. B. 50 MB) mit `rollOnFileSizeLimit` |
| Aufbewahrung | `Logging:RetainedFileCount`, Default 14, **Minimum 2** (garantiert ≥ 24 h) |
| Ablage | auf einem **persistenten Volume**; HA-Add-on und Docker-Default unter dem Datenverzeichnis (`{DataDirectory}/logs`), Compose/SPK mit ihrem persistenten Pfad |
| Lesen | `FileShare.ReadWrite + FileShare.Delete` (Serilog schreibt weiter) |
| Redaktion | beim Lesen **und** beim Export (`SecretRedactor`) |
| Limit | Standard 200, Maximum 2000 Einträge pro Anfrage; Zeitbudget 5 s |

#### 5.9.2 Ablage je Betriebsart

| Betriebsart | Zielpfad | Umsetzung |
|---|---|---|
| Docker Compose | `./logs` → `/var/log/comfobox` (Bind-Mount) | `COMFOBOX_Logging__Directory`; der Bind-Mount ist persistent |
| HA-Add-on | `/data/logs` | `AddOnOptionsProvider` setzt den Schlüssel, sobald `options.json` existiert |
| Synology SPK | `${VAR_DIR}/logs` | bleibt |
| Docker `run` | `/var/lib/comfobox/logs` | Dockerfile-Default; `/var/lib/comfobox` ist Volume |

> **Gemeinsame Regel:** Das konfigurierte Log-Verzeichnis muss auf einem
> persistenten Volume liegen. Der konkrete Pfad ist zweitrangig; entscheidend
> ist, dass er einen Container-/Add-on-Neustart überlebt.

> **Wichtig:** Das HA-Add-on darf `Logging:Directory` nicht dem Benutzer
> überlassen. Der Supervisor garantiert `/data`; `/var/log` ist flüchtig.

#### 5.9.3 API

| Methode | Route | Zweck |
|---|---|---|
| `GET` | `/api/diagnostics/logs` | **unverändert**: Ringpuffer (Sitzung) |
| `GET` | `/api/diagnostics/logs/stream` | **unverändert**: SSE-Live-Tail |
| `GET` | `/api/diagnostics/logs/history` | **neu**: persistierte Historie |
| `GET` | `/api/diagnostics/export` | **neu**: Diagnose-ZIP (siehe §5.11) |

`GET /api/diagnostics/logs/history`:

| Parameter | Typ | Standard | Bedeutung |
|---|---|---|---|
| `from` | ISO-8601 | `now - 24h` | Beginn des Zeitfensters |
| `to` | ISO-8601 | `now` | Ende |
| `level` | String | – | Minimaler Level |
| `source` | String | – | Teilstring der Logger-Kategorie |
| `search` | String | – | Volltext |
| `limit` | int | 200 | max. 2000 |
| `order` | `asc`/`desc` | `desc` | Sortierung |

Antwort (Objekt, nicht nur Array – wegen der Metadaten):

```json
{
  "entries": [
    {
      "timestamp": "2026-11-29T23:57:02.123Z",
      "level": "Warning",
      "source": "ComfoBox.Gateway.Bacnet.BacnetMstpTransport",
      "message": "Der MS/TP-Zustandsautomat wurde wegen eines Portfehlers beendet.",
      "exception": null,
      "properties": { "Port": "/dev/ttyUSB0", "RetryAttempt": "4" }
    }
  ],
  "truncated": false,
  "oldestAvailable": "2026-11-15T00:00:00Z",
  "newestAvailable": "2026-11-29T23:59:00Z",
  "scannedFiles": 2
}
```

**Parser-Regeln:**

- Dateinamen strikt `^gateway-(\d{8})\.jsonl$`; keine Pfad-Traversal.
- Neueste Datei zuerst; innerhalb der Datei neueste Zeile zuerst (Reverse-Line
  oder begrenzter Ringpuffer).
- `@t` → `timestamp`, `@l` → `level`, `@m` → `message`, `@x` → `exception`,
  `SourceContext` → `source`.
- Alle übrigen Properties werden übernommen, aber **redigiert**.
- Kaputte Zeilen werden übersprungen und gezählt (`skippedLines`), nicht als
  Fehler an den Client geworfen.
- Ist das Zeitbudget erreicht, wird `truncated = true` gesetzt.

#### 5.9.4 UI

Der Log-Viewer erhält einen Umschalter:

| Modus | Quelle | Verhalten |
|---|---|---|
| **Sitzung** | `InMemoryLogSink` | Live-Tail per SSE, Standard |
| **Persistiert (24 h)** | JSONL-Dateien | historische Liste, kein SSE, Zeitraum-Filter |

- Ist der Ringpuffer nach einem Neustart leer, zeigt die UI automatisch den
  persistierten Modus mit dem Hinweis „Der Sitzungspuffer ist leer – hier sind
  die Einträge der letzten 24 Stunden."
- Ein Banner nennt die tatsächlich verfügbare Historie
  (`oldestAvailable` … `newestAvailable`).
- Der Export-Button lädt das Diagnose-ZIP (§5.11), nicht nur die aktuelle Liste.

### 5.10 Incident-Snapshots und Bus-Metriken

#### 5.10.1 Bus-Metriken

Ein zweiter, **nicht rücksetzbarer** Beobachter sammelt die MS/TP-Ereignisse.
Ein Hintergrunddienst schreibt **einmal pro Minute** eine Zeile:

```json
{
  "timestamp": "2026-11-29T23:58:00Z",
  "state": "backoff",
  "port": "/dev/ttyUSB0",
  "thisStation": 4,
  "maxMaster": 127,
  "retryAttempt": 4,
  "tokenReceived": 120,
  "tokenPassed": 118,
  "tokenUsed": 2,
  "pollForMaster": 30,
  "soleMaster": 1,
  "framesReceived": 144,
  "framesSent": 122,
  "dataReceived": 12,
  "replyPosted": 0,
  "stationsSeen": [1, 3],
  "addressConflictSuspected": false
}
```

Ablage: `{DataDirectory}/bacnet/metrics-YYYYMMDD.jsonl`, Aufbewahrung
**3 Tage**. Die Werte sind **Deltas** seit der letzten Zeile, keine
Lebenszeit-Zähler.

#### 5.10.2 Incident-Snapshot

Ein Incident wird bei folgenden Übergängen erzeugt:

- `Online → Backoff`
- `Degraded → Backoff`
- `Backoff → Online` (Recovery, mit Dauer)
- `Disabled`/`Enabled` (manuelle Aktion)

Datei: `{DataDirectory}/incidents/incident-YYYYMMDDTHHMMSSZ-<seq>.json`

Inhalt:

```json
{
  "id": "20261129T231500Z-01",
  "startedAt": "2026-11-29T23:14:58Z",
  "detectedAt": "2026-11-29T23:15:00Z",
  "endedAt": null,
  "stateBefore": "online",
  "stateAfter": "backoff",
  "reason": "bus_silence",
  "port": "/dev/ttyUSB0",
  "baudrate": 38400,
  "thisStation": 4,
  "maxMaster": 127,
  "deviceId": 1,
  "retryAttempt": 4,
  "lastSuccessAt": "2026-11-29T23:14:41Z",
  "lastError": "timeout",
  "lastErrorMessage": "ReadProperty (Zone/SetPointNormal) timed out",
  "counters": { "tokenReceived": 120, "tokenPassed": 118, "soleMaster": 1 },
  "stationsSeen": [1, 3],
  "recentEvents": [
    { "kind": "TokenReceived", "station": 3, "frameType": 8, "timestamp": "2026-11-29T23:14:59.912Z" }
  ],
  "recentErrors": [
    { "timestamp": "2026-11-29T23:14:41Z", "source": "Bacnet", "code": "timeout", "message": "…" }
  ]
}
```

- `recentEvents`: die letzten **512** Ereignisse aus dem nicht rücksetzbaren
  Recorder.
- `recentErrors`: die letzten **50** Einträge aus `IErrorCollector`.
- Aufbewahrung: **30 Tage** oder **20 Dateien** (was zuerst greift).
- Schreiben passiert **asynchron** über einen `Channel`; der Transport-Thread
  wartet nie auf Datei-I/O.

#### 5.10.3 API

| Methode | Route | Zweck |
|---|---|---|
| `GET` | `/api/diagnostics/incidents` | Liste (Summary: id, startedAt, endedAt, duration, reason, recovered) |
| `GET` | `/api/diagnostics/incidents/{id}` | vollständiger Snapshot |
| `DELETE` | `/api/diagnostics/incidents/{id}` | löschen (Administrator) |

### 5.11 Diagnose-Export

`GET /api/diagnostics/export?hours=24` (Administrator) liefert ein ZIP:

```text
comfobox-diagnostics-20261129T235959Z.zip
├── manifest.json          # Version, Zeitpunkt, Uptime, Betriebsart, Zustand
├── status.json            # /api/status
├── health.json            # /api/health
├── errors.json            # /api/diagnostics/errors
├── config.redacted.json   # Konfiguration ohne Passwörter/Tokens
├── logs/
│   └── history-24h.jsonl  # redigierte, gefilterte Historie
├── bacnet/
│   ├── metrics-24h.jsonl
│   └── incidents/*.json
└── README.txt             # Was ist das, wie liest man es?
```

- Maximale Größe **50 MB**; wird sie überschritten, werden die ältesten
  Logzeilen weggelassen und `manifest.truncated = true` gesetzt.
- **Keine** Secrets: `config.redacted.json` enthält keine Passwort-Hashes,
  Tokens oder Broker-Passwörter; Logs werden über den redigierenden Reader
  erzeugt, nicht als Rohdatei kopiert.
- Der Export läuft als Stream (`Results.Stream`), nicht als vollständig
  gepufferte Datei im Speicher.

### 5.12 Log-Disziplin

| Regel | Umsetzung |
|---|---|
| Kein Logging im MS/TP-Hot-Path | unverändert: `IMstpObserver` sammelt, Auswertung außerhalb |
| Keine Zeile pro Item und Zyklus | Episoden-Logging (§5.5) |
| Keine Secrets | `SecretRedactor` beim Lesen/Export; Regel „nie loggen" bleibt |
| Zustandswechsel sichtbar | `Information` bei `Online`/`Disabled`, `Warning` bei `Backoff`, `Error` bei `Faulted` |
| Kein Flapping | Hysterese: `Degraded` erst nach 3 Fehlern oder `BusSilenceTimeout`; `Online` nach erstem Erfolg |
| Reconnect sichtbar | `Information` mit Versuch, Wartezeit und `nextRetryAt` |
| Bus-Metriken statt Frame-Flut | minütliche Aggregate, keine Einzelframes im Log |

---

## 6. API-Vertrag (Zusammenfassung)

### 6.1 Neue und geänderte Endpunkte

| Methode | Route | Auth | Antwort |
|---|---|---|---|
| `POST` | `/api/service/bacnet/disable` | Admin | `200` + `BacnetStatusDto` |
| `POST` | `/api/service/bacnet/enable` | Admin | `200` + `BacnetStatusDto` |
| `POST` | `/api/service/bacnet/restart` | Admin | `202` + `BacnetStatusDto` |
| `POST` | `/api/service/reconnect/bacnet` | Admin | `202` (Alias für `restart`) |
| `POST` | `/api/service/reconnect/mqtt` | Admin | `202` (bestehend, jetzt Admin) |
| `GET` | `/api/status` | gültiges Token | `200` + erweitertes `BacnetStatusDto` |
| `GET` | `/api/diagnostics/logs/history` | gültiges Token | `200` + `LogHistoryDto` |
| `GET` | `/api/diagnostics/incidents` | gültiges Token | `200` + `IncidentSummaryDto[]` |
| `GET` | `/api/diagnostics/incidents/{id}` | gültiges Token | `200` + `IncidentDto` |
| `GET` | `/api/diagnostics/export` | Admin | `200` + `application/zip` |
| `POST` | `/api/diagnostics/bacnet/observe` | Admin | `200` (bestehend, jetzt Admin) |
| `DELETE` | `/api/diagnostics/bacnet/observe` | Admin | `200` (bestehend, jetzt Admin) |
| `DELETE` | `/api/diagnostics/logs` | Admin | `204` (bestehend, jetzt Admin) |

### 6.2 `BacnetStatusDto` (Erweiterung)

```csharp
public sealed record BacnetStatusDto
{
    // bestehend – unverändert
    public required bool Connected { get; init; }
    public required string Port { get; init; }
    public bool Simulated { get; init; }
    public string? LastError { get; init; }

    // neu – additiv
    public bool Enabled { get; init; } = true;
    public string State { get; init; } = "unknown";
    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }
    public int RetryAttempt { get; init; }
    public string? LastErrorMessage { get; init; }
    public int ThisStation { get; init; }
    public int MaxMaster { get; init; }
    public long TxFrames { get; init; }
    public long RxFrames { get; init; }
}
```

> **Kompatibilitätsregel:** Feldnamen werden nicht umbenannt. Die
> HA-Integration liest weiterhin nur `connected`; unbekannte Felder werden
> ignoriert. `State` ist ein String (kein Enum), damit neue Zustände additiv
> möglich bleiben.

### 6.3 Fehlerantworten

| Situation | HTTP | `error` |
|---|---|---|
| BACnet ausgesetzt | `409` | `bacnet_disabled` |
| BACnet nicht verbunden (Backoff) | `409` | `bacnet_unavailable` |
| Schreibvorgang im falschen Zustand | `409` | `bacnet_not_online` |
| Port nicht öffnbar | `502` | `port_open_failed` |
| Kein Administrator | `403` | `forbidden` |
| Historie nicht lesbar | `503` | `log_history_unavailable` |

---

## 7. Konfiguration

### 7.1 Neue Schlüssel

| Schlüssel | Typ | Default | Bedeutung |
|---|---|---|---|
| `Bacnet:Enabled` | bool | `true` | BACnet beim Start aktiv; wird beim Aussetzen/Einschalten persistiert |
| `Bacnet:Reconnect:InitialDelaySeconds` | int | `5` | erster Reconnect-Abstand |
| `Bacnet:Reconnect:MaxDelaySeconds` | int | `300` | Obergrenze |
| `Bacnet:Reconnect:ResetAfterSeconds` | int | `300` | stabile Online-Zeit vor dem Reset |
| `Bacnet:Reconnect:JitterPercent` | int | `20` | Jitter (0–50) |
| `Bacnet:ProbeTimeoutSeconds` | int | `20` | Probe nach dem Port-Öffnen |
| `Bacnet:BusSilenceTimeoutSeconds` | int | `180` | Zeit ohne Erfolg, bis `Degraded → Backoff` |
| `Bacnet:AdapterEcho` | bool | `false` | Adapter spiegelt eigene Frames (für Adresskonflikt-Hinweis) |
| `Logging:RetainedFileCount` | int | `14` | Minimum **2** (24 h) |
| `Logging:History:MaxEntries` | int | `2000` | Obergrenze je History-Anfrage |
| `Logging:History:TimeBudgetSeconds` | int | `5` | Zeitbudget für das Lesen |
| `Diagnostics:Incidents:RetentionDays` | int | `30` | Aufbewahrung der Incidents |
| `Diagnostics:Incidents:MaxFiles` | int | `20` | Obergrenze der Incident-Dateien |
| `Diagnostics:BusMetrics:RetentionDays` | int | `3` | Aufbewahrung der Bus-Metriken |

### 7.2 Validierung

```csharp
services.AddOptions<BacnetOptions>()
    .Bind(configuration.GetSection(BacnetOptions.SectionName))
    .Validate(o => o.ThisStation != o.DeviceId,
        "Bacnet:ThisStation darf nicht der MAC-Adresse der ComfoBox (Bacnet:DeviceId) entsprechen.")
    .Validate(o => o.MaxMaster >= o.ThisStation,
        "Bacnet:MaxMaster muss mindestens Bacnet:ThisStation entsprechen.")
    .Validate(o => o.MaxMaster >= o.DeviceId,
        "Bacnet:MaxMaster muss mindestens Bacnet:DeviceId entsprechen.")
    .ValidateOnStart();
```

### 7.3 Laufzeitverhalten

| Schlüssel | Wirkt |
|---|---|
| `Bacnet:Enabled` | **sofort** (Aussetzen/Einschalten) |
| `Bacnet:Port`, `Bacnet:Baudrate` | **sofort** (Reconnect) |
| `Bacnet:DeviceId`, `Bacnet:ItemTimeoutMs` | **sofort** (bestehend) |
| `Bacnet:ThisStation`, `Bacnet:MaxMaster` | nach **Neustart** (mit Warnung in der UI) |
| Reconnect-/Probe-Zeiten | nach **Neustart** |

---

## 8. Datenhaltung

```text
{DataDirectory}/
├── config.json
├── writes.json
├── logs/
│   ├── gateway-20261128.jsonl
│   ├── gateway-20261129.jsonl
│   └── …
├── bacnet/
│   ├── metrics-20261128.jsonl
│   ├── metrics-20261129.jsonl
│   └── …
└── incidents/
    ├── incident-20261129T231500Z-01.json
    └── …
```

| Artefakt | Aufbewahrung | Max. Größe | Löschung |
|---|---|---|---|
| Logs | 14 Tage (Minimum 2 Dateien) | 50 MB je Datei | Serilog-Rotation |
| Bus-Metriken | 3 Tage | 1 MB je Datei | Aufräumdienst beim Start + täglich |
| Incidents | 30 Tage / 20 Dateien | 1 MB je Datei | Aufräumdienst beim Start + täglich |

Alle Pfade liegen auf einem persistenten Volume; in der Referenz unter dem
Datenverzeichnis, bei Compose/SPK am jeweiligen persistenten Pfad. Ein
schreibgeschütztes Verzeichnis ist ein **Startfehler** (oder ein klarer
`degraded`-Zustand mit Meldung), kein stiller Datenverlust.

---

## 9. Web-UI

### 9.1 Dashboard

| Element | Verhalten |
|---|---|
| Status-Kachel BACnet | zeigt `Online` / `Degraded` / `Backoff` / `Faulted` / `Disabled` als Tag |
| Button „BACnet neu verbinden" | ruft `POST /api/service/bacnet/restart`; Bestätigung; Spinner |
| Button „BACnet aussetzen" | Bestätigung mit Erklärung („keine Frames auf dem Bus, Werte veralten"); ruft `disable` |
| Button „BACnet einschalten" | nur sichtbar, wenn ausgesetzt; ruft `enable` |
| Banner | bei `Disabled`: dauerhafter Hinweis + Link zur Diagnose |
| Nächster Versuch | bei `Backoff`: „Nächster Versuch in 40 s (Versuch 4)" |
| Letzter Erfolg | relative Zeit + Tooltip mit absolutem Zeitpunkt |

### 9.2 Diagnoseseite

Neuer bzw. erweiterter Reiter **BACnet**:

- Zustandskarte (State, Enabled, Port, Station, MaxMaster, letzter Erfolg,
  nächster Versuch, Retry-Zähler).
- Steuerbuttons (Admin): „Neu verbinden", „Aussetzen", „Einschalten".
- Adresskonflikt-Hinweis (falls erkannt).
- Bus-Metriken der letzten 24 h (Tabelle/Chart: Token, PFM, SoleMaster,
  Stations).
- Incident-Liste mit Dauer, Grund, Recovery; Download je Incident.
- „Diagnose exportieren" (ZIP, 24 h).
- Bestehende Bus-Analyse bleibt erhalten; sie **löscht die Historie nicht mehr**.

### 9.3 Log-Viewer

- Umschalter „Sitzung" / „Persistiert (24 h)".
- Zeitraum-Filter (letzte 5 min / 15 min / Stunde / 24 h / 7 Tage).
- Banner mit `oldestAvailable`/`newestAvailable`.
- Bei leerem Sitzungspuffer automatisch persistierter Modus.
- „Exportieren" lädt das Diagnose-ZIP.
- Alle Texte in `de`, `en`, `fr`; Code-Bezeichner englisch.

### 9.4 Rechte

- Lesen: gültiges Token.
- Steuern (restart/enable/disable/observe/clear/export): Administrator.
- Nicht-Administratoren sehen die Buttons deaktiviert mit Tooltip
  „Administratorrechte erforderlich".

---

## 10. Fehlerverhalten und Randfälle

| Situation | Erwartetes Verhalten |
|---|---|
| USB-Adapter gezogen | Portfehler → `Backoff`, Port zu, keine Frames; nach dem Einstecken Reconnect ohne Neustart |
| Port vorhanden, Bus tot | Probe-Timeout → `Backoff`; kein 5-s-Daueröffnen; Health `degraded` |
| Wandsteuereinheit allein | Gateway im `Backoff`/`Disabled`: keine Frames; Wandsteuereinheit kann den Ring allein führen |
| Falsche Baudrate | Probe-Timeout; Fehlermeldung mit Hinweis „38400 prüfen" |
| `ThisStation` doppelt | Adresskonflikt-Hinweis; Bus-Metriken zeigen wiederholtes `SoleMaster` |
| `MaxMaster` zu klein | Startfehler (Validierung) |
| `MaxMaster` unplausibel groß | Warnung in der UI; kein automatisches Ändern |
| BACnet ausgesetzt, Schreibversuch | `409 bacnet_disabled`; Schreibzähler unverändert |
| BACnet ausgesetzt, Setup-/Port-Test | Test bleibt möglich (er öffnet den Port gezielt); die UI zeigt den Hinweis „BACnet ist ausgesetzt" |
| Log-Verzeichnis voll | Datei-Sink meldet Fehler; Gateway läuft weiter; UI-Hinweis; Export kann fehlschlagen |
| Log-Zeile kaputt | überspringen, zählen, `skippedLines` in der Antwort |
| Historie älter als Aufbewahrung | `oldestAvailable` zeigt den tatsächlichen Beginn; kein Fehler |
| Neustart während eines Incidents | Incident bleibt mit `endedAt = null`; beim Start wird er als „offen" markiert und beim nächsten Zustandswechsel geschlossen |
| Zeitwechsel (DST) | Zeitstempel UTC; Dateinamen nutzen UTC oder lokale Rotation – Dokumentation im Manifest |

---

## 11. Teststrategie

### 11.1 Unit-Tests (ComfoBox.Bacnet.Tests)

| Test | Prüft |
|---|---|
| `SendAsync_WhenDisconnected_DoesNotQueue` | Busruhe, Rückgabecode |
| `ClosePort_DrainsQueue_AndCancelsOutstanding` | kein Schwall nach Reconnect |
| `SendAsync_FireAndForget_DoesNotLeakOutstanding` | B3 |
| `SendFrame_WriteError_CompletesWithFault` | B15 |
| `Backoff_DoesNotResetOnPortOpen` | B1 |
| `Backoff_ResetsAfterStableOnline` | R2 |
| `ReconnectBackoff_UsesJitterWithinBounds` | R2 |
| `RequestReconnect_ResetsAttemptAndConnectsImmediately` | manueller Restart |
| `ProbeTimeout_ClosesPort_AndEntersBackoff` | §5.4 |
| `NoFramesWritten_DuringBackoff` | Busruhe (FakeSerialPort.Written) |

### 11.2 Gateway-Tests

| Test | Prüft |
|---|---|
| `Polling_DoesNotRun_WhenDisabled` | Polling-Gate |
| `Polling_AbortsCycle_WhenStateLeavesOnline` | kein Weiterpollen |
| `Health_IsDegraded_WhenNoReadSucceeds` | B5 |
| `Health_Recovers_AfterFirstSuccess` | Hysterese |
| `Write_WhenDisabled_ReturnsConflict_AndDoesNotCount` | R4/Schreibschutz |
| `Disable_PersistsInConfig` | Neustart-Festigkeit |
| `Enable_ResetsBackoff` | R4 |
| `RestartEndpoint_RebuildsTransport` | B7 |
| `ControlEndpoints_RequireAdmin` | B13 |
| `Status_ReportsStateAndRetry` | R3 |
| `AddressValidation_RejectsSameStationAndDeviceId` | R8 |
| `MaxMasterValidation_RejectsTooSmall` | R8 |

### 11.3 Log-/Diagnose-Tests

| Test | Prüft |
|---|---|
| `History_ReadsJsonlFiles_AndFilters` | §5.9 |
| `History_RedactsSecrets` | R9 |
| `History_SkipsCorruptLines` | Robustheit |
| `History_RespectsLimitAndTimeBudget` | Performance |
| `Incident_IsWrittenOnTransition` | R6 |
| `Incident_Retention_DeletesOldFiles` | Aufbewahrung |
| `Metrics_WrittenOncePerMinute` | §5.10 |
| `Export_ContainsExpectedEntries_AndNoSecrets` | R7 |
| `BusAnalyzer_DoesNotResetHistory` | B16 |

### 11.4 Contract- und Integrationstests

- `docs/topics.json` bleibt **unverändert**; alle 127 Topics + `/Set` +
  `/AsNumber` liefern dieselben Payloads.
- `ComfoBox/Connected` wird bei BACnet-Aussetzen **nicht** auf `0` gesetzt.
- `Status/Bacnet` enthält die neuen Felder, die alten bleiben.
- HA-Integration (`pytest custom_components/comfobox/tests -v`) bleibt grün;
  `bacnet_connected` wird bei `disabled` zu `off`.

### 11.5 Manuelle Abnahme (mit Hardware)

1. Adapter 10 Minuten ziehen, wieder einstecken → Reconnect ohne Neustart.
2. BACnet aussetzen, 10 Minuten warten, Wandsteuereinheit beobachten →
   keine Gateway-Frames; Wandsteuereinheit stabil.
3. BACnet einschalten → Verbindung innerhalb von `ProbeTimeout` + 1 Zyklus.
4. Container neu starten → Log-Viewer zeigt die letzten 24 h; Incident-Liste
   zeigt den Vorfall; `Bacnet:Enabled` bleibt ausgesetzt, wenn ausgesetzt.
5. Diagnose-ZIP herunterladen und öffnen; keine Passwörter/Tokens enthalten.

---

## 12. Kompatibilität und Migration

| Bereich | Änderung | Kompatibilität |
|---|---|---|
| MQTT-Topics | keine neuen Pflicht-Topics; `Status/Bacnet` additiv erweitert | **kompatibel** |
| `ComfoBox/Connected` | bleibt MQTT-LWT | **kompatibel** |
| REST | neue Endpunkte; `POST /api/service/reconnect/bacnet` bleibt als Alias | **additiv** |
| `BacnetStatusDto` | neue Felder mit Defaults | **additiv** |
| Konfiguration | neue Schlüssel mit Defaults; `Bacnet:Enabled=true` | **additiv** |
| HA-Integration | liest weiterhin `bacnet.connected` | **kompatibel** |
| Log-Verzeichnis | Docker-Default/HA-Add-on: unter dem Datenverzeichnis; Compose/SPK: persistenter Bind-Mount | Verhalten verbessert; alte Logs bleiben am alten Pfad lesbar, solange konfiguriert |
| Admin-Rechte | steuernde Endpunkte verlangen jetzt Admin | **bewusste Härtung**; in der Doku und im CHANGELOG nennen |

> **Kein** Bruch der MQTT-Garantie. Neue Topics sind nicht erforderlich; die
> Steuerung läuft über REST/UI. Ein späteres `ComfoBox/Command/BacnetEnabled`
> ist möglich, aber **nicht** Teil dieser Spec.

---

## 13. Umsetzung in Stufen

| Stufe | Inhalt | Warum zuerst | Stand |
|---|---|---|---|
| **P0 – Busruhe & ehrlicher Zustand** | Zustandsautomat, Backoff-Reset, Queue leeren, Polling-Gate, Health, echter Reconnect | verhindert den Schaden und macht ihn sichtbar | **umgesetzt** (2026-11-30) |
| **P1 – Aussetzen & UI** | `Bacnet:Enabled`, `disable`/`enable`/`restart`, Admin-Rechte, Dashboard/Diagnose, Status-DTO | erlaubt den Test „Gateway still – Wandsteuereinheit stabil?" | **umgesetzt** (2026-11-30) |
| **P2 – Persistente Historie** | Log-Verzeichnis vereinheitlichen, History-API, Log-Viewer-Modus, Retention | beantwortet „was war vor dem Neustart?" | offen (ADR-017) |
| **P3 – Incidents & Export** | Bus-Metriken, Incident-Snapshots, Diagnose-ZIP, Adresskonflikt-Hinweis | macht die nächste Analyse unabhängig vom Benutzer | offen (ADR-017) |

P0 und P1 sind die **Mindestmenge**, um den nächsten Ausfall beherrschbar zu
machen. P2/P3 liefern die Beweise für die Ursachensuche.

> **Umsetzung P0/P1 (2026-11-30):** `BacnetConnectionState` +
> `BacnetConnectionMonitor` (ComfoBox.Bacnet) und
> `BacnetConnectionController` (Gateway) führen den Zustand. Der Transport
> prüft die Busruhe in `SendAsync`, leert beim Schließen die Warteschlange und
> führt die Probe selbst aus; der Backoff wächst gestaffelt mit Jitter und wird
> erst nach 300 s stabilem `online` zurückgesetzt. Das Polling wartet auf den
> Zustand, und Health kommt aus dem Zyklusergebnis. `Bacnet:Enabled` steht in
> der `config.json`; `disable`/`enable`/`restart` sind administratorpflichtig.
> Tests: `BacnetResilienceTests` (Busruhe, Backoff, Probe, Queue,
> Schreibfehler), `BacnetConnectionTests` (Polling-Gate, Health,
> Schreibschutz, Persistenz, Adressvalidierung),
> `BacnetControlApiTests` (Status, Steuerung, Admin-Rechte).

---

## 14. Offene Fragen

| # | Frage | Vorschlag | Entscheidung |
|---|---|---|---|
| Q1 | Soll `Bacnet:Enabled` wirklich über Neustarts persistieren? | **Ja** – Wartungsschalter darf sich nicht selbst zurückstellen | ADR-016 |
| Q2 | Soll der Gateway im ausgesetzten Zustand passiv lauschen? | **Nein** in P1; optional in P3 als „Listen-only" mit klarer Warnung | offen |
| Q3 | Soll `MaxMaster` automatisch aus `StationsSeen` abgeleitet werden? | **Nein** – nur Vorschlag/Warnung; alle Master müssen übereinstimmen | ADR-016 |
| Q4 | Sollen persistierte Logs als Rohdatei oder redigiert ausgeliefert werden? | **Redigiert** – niemals Rohdatei über die API | ADR-017 |
| Q5 | Soll die Historie in SQLite liegen? | **Nein** – JSONL reicht, keine neue Abhängigkeit | ADR-017 |
| Q6 | Sollen Incidents automatisch an MQTT publiziert werden? | **Nein** – nur Status; Export/UI reicht | offen |

---

## 15. Definition of Done

- [ ] `BacnetConnectionState` existiert und wird von **einer** Stelle geführt
- [ ] Backoff wird erst nach `ResetAfterSeconds` stabilem `Online` zurückgesetzt
- [ ] Im Zustand `Backoff`/`Disabled` werden **keine** Anwendungsframes gesendet
- [ ] `ClosePort` leert die Sende-Queue und beendet offene Sends
- [ ] `SendAsync` mit `waitForTransmission: false` leakt nicht
- [ ] `SendFrame` meldet Schreibfehler als Fehler, nicht als Erfolg
- [ ] Polling läuft nur bei `Online`; Zyklus bricht bei Zustandswechsel ab
- [ ] Health ist `degraded`, wenn keine Reads gelingen; `online` erst nach Erfolg
- [ ] `Bacnet:Enabled` ist persistiert; `disable`/`enable`/`restart` funktionieren
- [ ] Steuernde Endpunkte verlangen Administratorrechte
- [ ] `BacnetStatusDto` und `Status/Bacnet` sind additiv erweitert
- [ ] `ComfoBox/Connected` bleibt MQTT-LWT und wird nicht für BACnet benutzt
- [ ] Schreiben bei ausgesetztem BACnet liefert `409` und verbraucht keinen Zähler
- [ ] Log-Verzeichnis ist in Compose, SPK und HA-Add-on persistent
- [ ] `GET /api/diagnostics/logs/history` liest, filtert und redigiert JSONL
- [ ] Log-Viewer hat „Sitzung" und „Persistiert (24 h)"
- [ ] Incident-Snapshots entstehen bei `Online → Backoff`
- [ ] Bus-Metriken werden minütlich geschrieben
- [ ] Diagnose-ZIP enthält keine Secrets
- [ ] `MaxMaster`/`ThisStation` werden validiert; Adresskonflikt-Hinweis existiert
- [ ] `docs/topics.json` unverändert; Contract-Tests grün
- [ ] HA-Integration-Tests grün
- [ ] Doku (Logging, Health, API, Deployment) und `CHANGELOG.md` aktualisiert
- [ ] Manuelle Abnahme §11.5 durchgeführt

---

## 16. Verwandte Dokumente

- [ADR-016 – Busruhe, Backoff und manuelles Aussetzen](../05-entscheidungen/adr-016-bacnet-busruhe-und-backoff.md)
- [ADR-017 – Persistente Log-Historie und Incident-Snapshots](../05-entscheidungen/adr-017-persistente-log-historie.md)
- [BACnet-Portierung](bacnet-portierung.md) – Protokollstack, Reconnect-Grundlagen
- [Logging](logging.md) – Serilog, Ringpuffer, Log-Viewer
- [Health & Status](health-und-status.md) – Zustandsmodell, Status-Topics
- [Datenmodell & API](datenmodell-und-api.md) – REST/SSE-Vertrag
- [MQTT-Kompatibilität](../04-migration/mqtt-kompatibilitaet.md) – der bindende Vertrag
- [Konfiguration & Secrets](../03-deployment/konfiguration-und-secrets.md) – Settings und Ablage
- [Inbetriebnahme/Betrieb](../benutzer/06-bedienung.md) – Benutzersicht
- [Befunde](../01-ist-zustand/befunde.md) – Befund A8 (Spin-Loop/Reconnect)
