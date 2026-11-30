namespace ComfoBox.Gateway.Api.Models;

/// <summary>
/// Der vollständige Laufzeitstatus des Gateways.
/// </summary>
/// <remarks>
/// <b>Die Feldnamen sind verbindlich</b> - die Home-Assistant-Integration liest
/// sie unverändert. Sie dürfen nicht umbenannt werden.
/// </remarks>
public sealed record StatusReport
{
    /// <summary>
    /// Die Geräte-Id, z. B. <c>comfobox1</c>.
    /// </summary>
    public required string DeviceId { get; init; }

    /// <summary>
    /// Die Version des Gateways.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// Die Laufzeit in Sekunden.
    /// </summary>
    public required long UptimeSeconds { get; init; }

    /// <summary>
    /// Der Zustand der BACnet-Verbindung.
    /// </summary>
    public required BacnetStatusDto Bacnet { get; init; }

    /// <summary>
    /// Der Zustand der MQTT-Verbindung.
    /// </summary>
    public required MqttStatusDto Mqtt { get; init; }

    /// <summary>
    /// Der Zustand des 24-h-Schreibzählers.
    /// </summary>
    public required WriteStatusDto Writes { get; init; }
}

/// <summary>
/// Der Zustand der BACnet-Verbindung.
/// </summary>
/// <remarks>
/// <b>Die Feldnamen sind verbindlich</b> - die Home-Assistant-Integration
/// liest <c>connected</c> unverändert. Die neuen Felder sind **additiv**:
/// unbekannte Felder werden von der Integration ignoriert.
/// </remarks>
public sealed record BacnetStatusDto
{
    /// <summary>
    /// Ist die ComfoBox erreichbar?
    /// </summary>
    /// <remarks>
    /// <c>true</c> nur im Zustand <c>online</c> - nicht bei „Port offen".
    /// </remarks>
    public required bool Connected { get; init; }

    /// <summary>
    /// Der serielle Port, z. B. <c>/dev/ttyUSB0</c>.
    /// </summary>
    public required string Port { get; init; }

    /// <summary>
    /// Läuft der Gateway im Simulationsbetrieb (ohne ComfoBox)?
    /// </summary>
    /// <remarks>
    /// Siehe ADR-013. In diesem Betrieb werden keine Werte von einem Gerät
    /// gelesen - die Werte kommen aus dem Katalog oder aus einer Wert-Datei.
    /// </remarks>
    public bool Simulated { get; init; }

    /// <summary>
    /// Der letzte Fehler (oder <c>null</c>).
    /// </summary>
    public string? LastError { get; init; }

    /// <summary>
    /// Ist BACnet aktiviert (nicht ausgesetzt)?
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Der Verbindungszustand als Text, z. B. <c>online</c> oder <c>backoff</c>.
    /// </summary>
    /// <remarks>
    /// Bewusst eine Zeichenkette: neue Zustände bleiben so additiv möglich.
    /// </remarks>
    public string State { get; init; } = "unknown";

    /// <summary>
    /// Seit wann gilt dieser Zustand?
    /// </summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>
    /// Der letzte bestätigte Buszugriff (oder <c>null</c>).
    /// </summary>
    public DateTimeOffset? LastSuccessAt { get; init; }

    /// <summary>
    /// Der geplante Zeitpunkt des nächsten Verbindungsversuchs (oder <c>null</c>).
    /// </summary>
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>
    /// Der laufende Versuchszähler des Reconnects.
    /// </summary>
    public int RetryAttempt { get; init; }

    /// <summary>
    /// Die menschenlesbare Meldung zum letzten Fehler (oder <c>null</c>).
    /// </summary>
    public string? LastErrorMessage { get; init; }

    /// <summary>
    /// Die MSTP-Adresse des Gateways.
    /// </summary>
    public int ThisStation { get; init; }

    /// <summary>
    /// Die höchste MSTP-Adresse im Segment.
    /// </summary>
    public int MaxMaster { get; init; }

    /// <summary>
    /// Die Anzahl der gesendeten Busframes seit Prozessstart.
    /// </summary>
    public long TxFrames { get; init; }

    /// <summary>
    /// Die Anzahl der empfangenen Busframes seit Prozessstart.
    /// </summary>
    public long RxFrames { get; init; }
}

/// <summary>
/// Der Zustand der MQTT-Verbindung.
/// </summary>
public sealed record MqttStatusDto
{
    /// <summary>
    /// Ist die MQTT-Anbindung überhaupt aktiviert?
    /// </summary>
    /// <remarks>
    /// Bei <c>false</c> (Konfiguration <c>Mqtt:Enabled=false</c>) wird kein
    /// Broker verbunden - <see cref="Connected"/> ist dann ebenfalls
    /// <c>false</c>. Die Home-Assistant-Integration über REST/SSE ist davon
    /// nicht betroffen.
    /// </remarks>
    public required bool Enabled { get; init; }

    /// <summary>
    /// Ist mindestens ein Broker verbunden?
    /// </summary>
    public required bool Connected { get; init; }

    /// <summary>
    /// Die Broker (durch Komma getrennt), z. B. <c>core-mosquitto</c>.
    /// </summary>
    public required string Broker { get; init; }
}

/// <summary>
/// Der Zustand des 24-h-Schreibzählers.
/// </summary>
public sealed record WriteStatusDto
{
    /// <summary>
    /// Die Anzahl der Schreibvorgänge im Fenster.
    /// </summary>
    public required int Count { get; init; }

    /// <summary>
    /// Das Limit (<c>0</c> = kein Limit).
    /// </summary>
    public required int Limit { get; init; }

    /// <summary>
    /// Der Zeitpunkt, zu dem das Fenster zurückgesetzt wird (oder <c>null</c>).
    /// </summary>
    public DateTimeOffset? ResetsAt { get; init; }
}
