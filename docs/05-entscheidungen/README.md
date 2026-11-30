# 05 – Architektur-Entscheidungen (ADR)

Ein **Architecture Decision Record** (ADR) dokumentiert eine Entscheidung, ihre Begründung und
ihre Konsequenzen. Ein ADR ist **unveränderlich** – eine geänderte Entscheidung wird durch ein
**neues** ADR ersetzt, das das alte ersetzt (Status `Superseded`).

## 1. Konventionen

| Feld | Bedeutung |
|---|---|
| **Status** | `Proposed` → `Accepted` → (`Deprecated` \| `Superseded`) |
| **Datum** | Datum der Entscheidung |
| **Kontext** | Die Ausgangslage und die Kräfte, die wirken |
| **Entscheidung** | Was wird entschieden |
| **Alternativen** | Welche Optionen erwogen und verworfen wurden |
| **Konsequenzen** | Was das nach sich zieht (positiv **und** negativ) |

## 2. Übersicht

| ADR | Titel | Status |
|---|---|---|
| [ADR-001](adr-001-dotnet-version.md) | Ziel-Framework .NET 10 (LTS) | Accepted |
| [ADR-002](adr-002-mqtt-client.md) | MQTT-Library: Wechsel von M2Mqtt zu MQTTnet 5 | Accepted |
| [ADR-003](adr-003-frontend.md) | Frontend: Angular 22 + Optimus UI | Accepted |
| [ADR-004](adr-004-containerisierung.md) | Betrieb als Container-Image auf Synology DS923+ | Accepted |
| [ADR-005](adr-005-api-stil.md) | Schnittstelle Gateway ↔ UI: REST + SSE | Accepted |
| [ADR-006](adr-006-item-katalog.md) | Item-Katalog als deklarative Domäne | Accepted |
| [ADR-007](adr-007-ein-container-image.md) | Ein einziges Container-Image für Gateway und Web-UI | Accepted |
| [ADR-008](adr-008-synology-spk.md) | Installation als Synology-Paket (SPK) mit Getting-Started-Assistenten | Accepted |
| [ADR-009](adr-009-ha-integration-ohne-mqtt.md) | Home Assistant: Integration über das Gateway statt eigenem BACnet-Stack | Accepted |
| [ADR-010](adr-010-benutzerdokumentation.md) | Benutzerdokumentation: eine Quelle, drei Auslieferungskanäle | Accepted |
| [ADR-011](adr-011-logging-serilog-und-ringbuffer.md) | Logging: Serilog als Provider, In-Memory-Ringbuffer (1000) für die Web-UI | Accepted |
| [ADR-012](adr-012-api-zugriffskontrolle.md) | Zugriffskontrolle der REST-API: Bearer-Token, Administrator, LAN-Modus | Accepted |
| [ADR-013](adr-013-vergleich-ohne-geraet.md) | Vergleich ohne Gerät: Simulationsbetrieb im Gateway + Golden-Master-Vergleich | Accepted |
| [ADR-014](adr-014-topics-v2-namensraum-und-expertenmodus.md) | Topics V2: Namensraum `Status/`/`Config/` und Experten-Modus für neue schreibbare Topics | Accepted |
| [ADR-015](adr-015-baugruppen-verfuegbarkeit.md) | Baugruppen-Verfügbarkeit statt Energie- und COP-Topics (Typ-Parameter, Sentinel 32767) | Accepted |
| [ADR-016](adr-016-bacnet-busruhe-und-backoff.md) | BACnet: Busruhe, gestaffelter Backoff und manuelles Aussetzen | Accepted (P0/P1 umgesetzt) |
| [ADR-017](adr-017-persistente-log-historie.md) | Persistente Log-Historie und Incident-Snapshots für die Web-UI | Proposed |

## 3. Offene Entscheidungen (noch kein ADR)

Diese Fragen sind noch offen und werden nach Rückmeldung zu ADRs
(siehe [offene Fragen](../02-modernisierung/uebersicht-und-zielbild.md#9-offene-fragen-entscheidung-durch-den-auftraggeber)):

| # | Frage | Mögliche ADR |
|---|---|---|
| Q1 | Eingebetteter Broker im Gateway? | ADR-009 (optional) |
| Q2 | Authentifizierung der Web-UI | **entschieden:** Bearer-Token + Basic (Administrator) + Cookie für die UI, siehe [ADR-005](adr-005-api-stil.md), [ADR-008](adr-008-synology-spk.md) und [ADR-012](adr-012-api-zugriffskontrolle.md) |
| Q3 | Ein oder mehrere ComfoBox-Geräte? | ADR-010 (falls >1) |
| Q4 | `ExpertMode` zur Laufzeit umschaltbar? | **entschieden:** ja, umschaltbar in der Konfigurationsseite, siehe [ADR-005](adr-005-api-stil.md) |
| Q5 | `MaxNumberOfWritesPer24h` pro Item oder global? | ADR-011 (falls verfeinert) |
| Q6 | Discovery-Prefix konfigurierbar? | Teil von ADR-002 |
