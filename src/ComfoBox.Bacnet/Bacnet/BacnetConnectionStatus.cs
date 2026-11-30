namespace ComfoBox.Bacnet;

/// <summary>
/// Ein Schnappschuss des BACnet-Verbindungszustands.
/// </summary>
/// <remarks>
/// Der Schnappschuss ist unveränderlich: die Oberfläche, der MQTT-Status und
/// die Health-Meldung lesen ihn, ohne dass ein Wechsel dazwischen die Werte
/// zerreißt.
/// </remarks>
public sealed record BacnetConnectionStatus
{
    /// <summary>Der aktuelle Zustand.</summary>
    public required BacnetConnectionState State { get; init; }

    /// <summary>Seit wann gilt dieser Zustand?</summary>
    public DateTimeOffset Since { get; init; }

    /// <summary>Der letzte bestätigte Buszugriff (oder <c>null</c>).</summary>
    public DateTimeOffset? LastSuccessAt { get; init; }

    /// <summary>Der kurze Fehlercode des letzten Fehlers (oder <c>null</c>).</summary>
    public string? LastError { get; init; }

    /// <summary>Die menschenlesbare Meldung zum letzten Fehler (oder <c>null</c>).</summary>
    public string? LastErrorMessage { get; init; }

    /// <summary>Der geplante Zeitpunkt des nächsten Verbindungsversuchs (oder <c>null</c>).</summary>
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>Der laufende Versuchszähler des Reconnects.</summary>
    public int RetryAttempt { get; init; }

    /// <summary>Die Anzahl der gesendeten Busframes seit Prozessstart.</summary>
    public long TxFrames { get; init; }

    /// <summary>Die Anzahl der empfangenen Busframes seit Prozessstart.</summary>
    public long RxFrames { get; init; }

    /// <summary>
    /// Darf der Anwendungs-Takt senden und pollen?
    /// </summary>
    /// <remarks>
    /// Das gilt für <see cref="BacnetConnectionState.Online"/> und
    /// <see cref="BacnetConnectionState.Degraded"/>: im Degraded-Zustand läuft
    /// das Polling weiter, damit der nächste Erfolg den Zustand zurückführt.
    /// </remarks>
    public bool IsPollable =>
        State is BacnetConnectionState.Online or BacnetConnectionState.Degraded;
}
