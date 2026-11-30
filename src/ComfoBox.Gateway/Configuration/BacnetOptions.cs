using System.ComponentModel.DataAnnotations;

namespace ComfoBox.Gateway.Configuration;

/// <summary>
/// Die Einstellungen der BACnet-Anbindung.
/// </summary>
public sealed class BacnetOptions
{
    /// <summary>
    /// Der Name des Konfigurationsabschnitts.
    /// </summary>
    public const string SectionName = "Bacnet";

    /// <summary>
    /// Die von BACnet unterstützten Baudraten.
    /// </summary>
    public static readonly int[] AllowedBaudrates = [9600, 19200, 38400, 57600, 76800, 115200];

    /// <summary>
    /// Ist BACnet aktiv?
    /// </summary>
    /// <remarks>
    /// <para>
    /// Der Wert wird in der <c>config.json</c> unter <c>Bacnet:Enabled</c>
    /// persistiert und überlebt einen Neustart. Ein Wartungsschalter, der sich
    /// nach einem Container-Neustart selbst wieder einschaltet, wäre eine
    /// Falle (→ ADR-016, E4).
    /// </para>
    /// <para>
    /// Bei <c>false</c> ist der Port geschlossen, es wird nicht gepollt, und
    /// Schreibversuche werden mit <c>409 bacnet_disabled</c> abgelehnt -
    /// **ohne** den Schreibzähler zu verbrauchen.
    /// </para>
    /// </remarks>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Die Reconnect- und Probe-Zeiten.
    /// </summary>
    public BacnetReconnectOptions Reconnect { get; init; } = new();

    /// <summary>
    /// Zeitfenster der Verbindungsprobe nach dem Öffnen des Ports.
    /// </summary>
    /// <remarks>
    /// Das Öffnen des Ports ist kein Beweis: erst ein IAm oder eine
    /// bestätigte ReadProperty-Antwort macht den Bus „Online".
    /// </remarks>
    [Range(1, 300)]
    public int ProbeTimeoutSeconds { get; init; } = 20;

    /// <summary>
    /// Zeit ohne bestätigten Zugriff, nach der ein Online-Bus in den Backoff
    /// geht.
    /// </summary>
    [Range(10, 3600)]
    public int BusSilenceTimeoutSeconds { get; init; } = 180;

    /// <summary>
    /// Spiegelt der Adapter die eigenen Frames?
    /// </summary>
    /// <remarks>
    /// Wird für den Adresskonflikt-Hinweis der Diagnose gebraucht: erscheint
    /// die eigene MSTP-Adresse in den beobachteten Stationen, ist sie
    /// doppelt belegt - es sei denn, der Adapter spiegelt nur.
    /// </remarks>
    public bool AdapterEcho { get; init; }

    /// <summary>
    /// Der serielle Port, z. B. <c>COM3</c> oder <c>/dev/ttyUSB0</c>.
    /// </summary>
    [Required]
    [RegularExpression(@"^\S+$", ErrorMessage = "Bacnet:Port darf nicht leer sein.")]
    public string Port { get; init; } = string.Empty;

    /// <summary>
    /// Die Baudrate des seriellen Ports.
    /// </summary>
    /// <remarks>
    /// Der ComfoBox muss auf <c>38400</c> umgestellt sein (Werks-Default 76800).
    /// </remarks>
    [Range(9600, 115200)]
    public int Baudrate { get; init; } = 38400;

    /// <summary>
    /// Die Geräte-Instanz der ComfoBox am Bus (ELESTA: 1).
    /// </summary>
    [Range(0, 254)]
    public int DeviceId { get; init; } = 1;

    /// <summary>
    /// Die MSTP-Adresse dieses Knotens.
    /// </summary>
    [Range(0, 254)]
    public int ThisStation { get; init; } = 3;

    /// <summary>
    /// Die höchste MAC-Adresse im Netzsegment.
    /// </summary>
    [Range(0, 254)]
    public int MaxMaster { get; init; } = 127;

    /// <summary>
    /// Das Zeitfenster je Item in Millisekunden.
    /// </summary>
    /// <remarks>
    /// Je Item, damit ein hängender Wert nicht den ganzen Poll-Zyklus
    /// blockiert.
    /// </remarks>
    [Range(100, 60000)]
    public int ItemTimeoutMs { get; init; } = 3000;

    /// <summary>
    /// Die Anzahl der Versuche je Anfrage.
    /// </summary>
    [Range(1, 10)]
    public int Retries { get; init; } = 3;

    /// <summary>
    /// Die Priorität, mit der Werte geschrieben werden.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>0</c> = keine Priorität senden (Vorgabe, entspricht dem Altbestand).
    /// <c>1</c>…<c>16</c> = Priorität mitschicken (<c>1</c> ist die höchste).
    /// </para>
    /// <para>
    /// Die ComfoBox legt ihre Stellwerte in priorisierten Analog-Values ab.
    /// Antwortet sie auf einen Schreibvorgang mit <c>write-access-denied</c>,
    /// verlangt sie eine Priorität - dann hier z. B. <c>8</c> eintragen
    /// (die übliche Stufe für Bedienereingriffe).
    /// </para>
    /// </remarks>
    [Range(0, 16)]
    public int WritePriority { get; init; }

    /// <summary>
    /// Läuft der Gateway ohne echte ComfoBox?
    /// </summary>
    /// <remarks>
    /// <para>
    /// In diesem Fall wird der BACnet-Client durch
    /// <see cref="Bacnet.SimulatedBacnetClient"/> ersetzt: Es wird kein
    /// serieller Port geöffnet, die Werte kommen aus dem Item-Katalog
    /// (deterministisch) oder aus einer Wert-Datei.
    /// </para>
    /// <para>
    /// Zweck: der Parallelvergleich aus Phase 7 (zwei Gateways nebeneinander)
    /// und die automatisierten Tests - ohne ComfoBox und ohne USB-Adapter.
    /// Siehe ADR-013.
    /// </para>
    /// </remarks>
    public bool Simulation { get; init; }

    /// <summary>
    /// Pfad zu einer JSON-Datei mit Wert-Overrides für die Simulation.
    /// </summary>
    /// <remarks>
    /// Format: <c>{ "values": { "Zone/OperationMode": "Comfort", "Zone/Temp": 21.5 } }</c>.
    /// Ohne Datei werden die generierten (deterministischen) Werte verwendet.
    /// </remarks>
    public string? SimulationValuesPath { get; init; }

    /// <summary>
    /// Prüft, ob die Baudrate von BACnet unterstützt wird.
    /// </summary>
    /// <param name="baudrate">Die zu prüfende Baudrate.</param>
    public static bool IsAllowedBaudrate(int baudrate) => Array.IndexOf(AllowedBaudrates, baudrate) >= 0;

    /// <summary>
    /// Prüft die MSTP-Adressen gegeneinander.
    /// </summary>
    /// <param name="options">Die Einstellungen.</param>
    /// <param name="error">Die Fehlermeldung (oder <c>null</c>).</param>
    /// <returns><c>true</c>, wenn die Adressen plausibel sind.</returns>
    /// <remarks>
    /// <para>
    /// <c>ThisStation</c> darf nicht gleich <c>DeviceId</c> sein - sonst
    /// kollidiert der Gateway mit der MAC-Adresse der ComfoBox.
    /// </para>
    /// <para>
    /// <c>MaxMaster</c> muss mindestens <c>ThisStation</c> und
    /// <c>DeviceId</c> abdecken: der Ring läuft nur bis zu dieser Adresse.
    /// Die Werte werden **geprüft**, aber nicht automatisch geändert - alle
    /// Master im Segment müssen denselben <c>MaxMaster</c> verwenden.
    /// </para>
    /// </remarks>
    public static bool TryValidateStations(BacnetOptions options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.ThisStation == options.DeviceId)
        {
            error = "Bacnet:ThisStation darf nicht der MAC-Adresse der ComfoBox (Bacnet:DeviceId) entsprechen.";
            return false;
        }

        if (options.MaxMaster < options.ThisStation)
        {
            error = "Bacnet:MaxMaster muss mindestens Bacnet:ThisStation entsprechen.";
            return false;
        }

        if (options.MaxMaster < options.DeviceId)
        {
            error = "Bacnet:MaxMaster muss mindestens Bacnet:DeviceId entsprechen.";
            return false;
        }

        error = null;
        return true;
    }
}

/// <summary>
/// Die Reconnect-Zeiten der BACnet-Verbindung.
/// </summary>
/// <remarks>
/// Die Zeiten wirken nach einem Neustart. Der Backoff wächst gestaffelt
/// (5 s → 10 s → … → 300 s) und wird erst nach einer stabilen Online-Phase
/// zurückgesetzt (→ ADR-016, E2).
/// </remarks>
public sealed class BacnetReconnectOptions
{
    /// <summary>Wartezeit vor dem ersten Reconnect-Versuch in Sekunden.</summary>
    [Range(1, 300)]
    public int InitialDelaySeconds { get; init; } = 5;

    /// <summary>Obergrenze des Backoffs in Sekunden.</summary>
    [Range(10, 3600)]
    public int MaxDelaySeconds { get; init; } = 300;

    /// <summary>Stabile Online-Zeit vor dem Zurücksetzen des Zählers in Sekunden.</summary>
    [Range(30, 7200)]
    public int ResetAfterSeconds { get; init; } = 300;

    /// <summary>Streuung des Reconnect-Abstands in Prozent (0–50).</summary>
    [Range(0, 50)]
    public int JitterPercent { get; init; } = 20;
}
