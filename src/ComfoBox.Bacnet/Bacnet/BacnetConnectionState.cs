namespace ComfoBox.Bacnet;

/// <summary>
/// Der Verbindungszustand des BACnet-Busses.
/// </summary>
/// <remarks>
/// <para>
/// Ein einziger Zustand ersetzt die verstreuten Einzelwerte („Port offen",
/// „letzter Leseversuch erfolgreich", „letzter Fehler"). Er wird von **einer**
/// Stelle geführt (<see cref="BacnetConnectionMonitor"/>) und von Transport,
/// Polling, Health und Oberfläche gelesen.
/// </para>
/// <para>
/// Außerhalb von <see cref="Connecting"/>, <see cref="Online"/> und
/// <see cref="Degraded"/> verlässt **kein** Anwendungsframe den Prozess.
/// </para>
/// </remarks>
public enum BacnetConnectionState
{
    /// <summary>Bewusst ausgesetzt - Port zu, kein Senden, kein Polling.</summary>
    Disabled,

    /// <summary>Port offen, Ring wird aufgebaut, noch kein Beweis.</summary>
    Connecting,

    /// <summary>Mindestens ein bestätigter Buszugriff im Zeitfenster.</summary>
    Online,

    /// <summary>Einzelne Fehler, aber kürzlich noch Erfolg.</summary>
    Degraded,

    /// <summary>Port zu, Wartezeit vor dem nächsten Versuch läuft.</summary>
    Backoff,

    /// <summary>Wiederholt gescheitert - nächster Versuch im Maximalabstand.</summary>
    Faulted,
}

/// <summary>
/// Die Textform der Verbindungszustände für Status-API und MQTT.
/// </summary>
/// <remarks>
/// Der Status wird als **Zeichenkette** übertragen (nicht als Zahl): so
/// bleiben neue Zustände additiv möglich, ohne dass ein Empfänger bricht.
/// </remarks>
public static class BacnetConnectionStates
{
    /// <summary>
    /// Die Textform eines Zustands, z. B. <c>backoff</c>.
    /// </summary>
    /// <param name="state">Der Zustand.</param>
    /// <returns>Die Textform.</returns>
    public static string ToStatusString(this BacnetConnectionState state) => state switch
    {
        BacnetConnectionState.Disabled => "disabled",
        BacnetConnectionState.Connecting => "connecting",
        BacnetConnectionState.Online => "online",
        BacnetConnectionState.Degraded => "degraded",
        BacnetConnectionState.Backoff => "backoff",
        BacnetConnectionState.Faulted => "faulted",
        _ => "unknown",
    };
}
