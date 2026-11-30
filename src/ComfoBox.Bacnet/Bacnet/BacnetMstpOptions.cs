using ComfoBox.Bacnet.Serial;

namespace ComfoBox.Bacnet;

/// <summary>
/// Optionen für den MS/TP-Transport.
/// </summary>
public sealed class BacnetMstpOptions
{
    /// <summary>
    /// MSTP-This-Station: die MAC-Adresse dieses Knotens (0..254).
    /// </summary>
    /// <remarks>
    /// Laut Gerätedokumentation ist der Wert <c>3</c> (<c>BacnetClientId</c>).
    /// Der Wert 255 ist als Broadcast reserviert und hier nicht zulässig.
    /// </remarks>
    public short ThisStation { get; init; } = 3;

    /// <summary>
    /// Höchste MAC-Adresse im Netzsegment. Bestimmt die Ring-Wraps.
    /// </summary>
    public byte MaxMaster { get; init; } = 127;

    /// <summary>
    /// Anzahl der Frames, die pro Token gesendet werden dürfen.
    /// </summary>
    public byte MaxInfoFrames { get; init; } = 1;

    /// <summary>
    /// Anzahl der Tokens, nach denen eine Poll-For-Master-Runde läuft.
    /// </summary>
    public byte MaxPoll { get; init; } = 50;

    /// <summary>
    /// Frame-Protokollierung auf Debug-Level.
    /// </summary>
    /// <remarks>
    /// <b>Ohne Wirkung im laufenden Betrieb:</b> der MS/TP-Token hat nur
    /// wenige Millisekunden Zeit. Ein Log-Eintrag im Hot-Path würde das
    /// Zeitfenster sprengen und den Bus stören. Die Zustände werden stattdessen
    /// über <see cref="IMstpObserver"/> gesammelt und **außerhalb** des
    /// Zustandsautomaten ausgewertet - siehe <see cref="MstpEventRecorder"/>.
    /// </remarks>
    public bool StateLogging { get; init; }

    /// <summary>
    /// Serielle Parameter (Portname, Baudrate, Timeouts).
    /// </summary>
    public BacnetSerialOptions Serial { get; init; } = new();

    /// <summary>
    /// Wartezeit vor dem ersten Reconnect-Versuch nach einem Portfehler.
    /// </summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Obergrenze für den exponentiellen Reconnect-Backoff.
    /// </summary>
    /// <remarks>
    /// Der Deckel liegt bei 300 s: ein Adapter, der zwar vorhanden ist, aber
    /// keinen Verkehr sieht, darf nicht im Minutentakt einen neuen MS/TP-Ring
    /// aufbauen (→ ADR-016).
    /// </remarks>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// Streuung des Reconnect-Abstands in Prozent (0…50).
    /// </summary>
    /// <remarks>
    /// Ohne Jitter könnten Gateway und Wandsteuereinheit im Gleichtakt
    /// kollidieren.
    /// </remarks>
    public int ReconnectJitterPercent { get; init; } = 20;

    /// <summary>
    /// Dauer einer ununterbrochenen Online-Phase, nach der der Backoff
    /// zurückgesetzt wird.
    /// </summary>
    public TimeSpan StableOnlineResetAfter { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// Anzahl der bestätigten Zugriffe, die eine stabile Online-Phase
    /// nachweisen muss.
    /// </summary>
    public int StableOnlineResetAfterAccesses { get; init; } = 5;

    /// <summary>
    /// Ab diesem Versuch gilt der Zustand als
    /// <see cref="BacnetConnectionState.Faulted"/>.
    /// </summary>
    public int FaultedAfterAttempts { get; init; } = 6;

    /// <summary>
    /// Zeitfenster der Probe nach dem Öffnen des Ports.
    /// </summary>
    /// <remarks>
    /// Das Öffnen des Ports ist **kein** Beweis: erst ein IAm oder eine
    /// bestätigte ReadProperty-Antwort macht den Bus „Online".
    /// </remarks>
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Zeit ohne bestätigten Zugriff, nach der ein Online-Bus in den Backoff
    /// geht.
    /// </summary>
    public TimeSpan BusSilenceTimeout { get; init; } = TimeSpan.FromSeconds(180);
}
