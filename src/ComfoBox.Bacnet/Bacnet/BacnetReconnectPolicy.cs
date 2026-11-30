namespace ComfoBox.Bacnet;

/// <summary>
/// Berechnet den gestaffelten Reconnect-Abstand des BACnet-Transports.
/// </summary>
/// <remarks>
/// <para>
/// Der Abstand wächst exponentiell:
/// </para>
/// <code>
/// 5 s → 10 s → 20 s → 40 s → 80 s → 160 s → 300 s (Deckel)
/// </code>
/// <para>
/// Jeder Wert wird um <see cref="BacnetMstpOptions.ReconnectJitterPercent"/>
/// gestreut (±20 %). Der Jitter verhindert, dass Gateway und
/// Wandsteuereinheit im Gleichtakt kollidieren.
/// </para>
/// <para>
/// <b>Der Zähler wird nicht beim Öffnen des Ports zurückgesetzt</b> - das war
/// die Ursache von Befund B1: bei vorhandenem Adapter und totem Bus öffnete
/// der Gateway alle 5 s neu und störte damit den Ring. Zurückgesetzt wird
/// erst nach einer stabilen <see cref="BacnetConnectionState.Online"/>-Phase
/// (siehe <see cref="IsStableOnline"/>).
/// </para>
/// </remarks>
public sealed class BacnetReconnectPolicy
{
    private readonly Random _random;
    private int _attempt;

    /// <summary>
    /// Erzeugt die Richtlinie.
    /// </summary>
    /// <param name="options">Die Transport-Optionen.</param>
    /// <param name="random">Die Zufallsquelle für den Jitter (oder <c>null</c>).</param>
    public BacnetReconnectPolicy(BacnetMstpOptions options, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        Options = options;
        _random = random ?? Random.Shared;
    }

    /// <summary>
    /// Die Optionen, aus denen die Zeiten kommen.
    /// </summary>
    public BacnetMstpOptions Options { get; }

    /// <summary>
    /// Der laufende Versuchszähler (0 = noch kein Fehlversuch).
    /// </summary>
    public int Attempt => Volatile.Read(ref _attempt);

    /// <summary>
    /// Wurde bereits eine stabile Online-Phase gemessen?
    /// </summary>
    public bool StableOnlineMeasured { get; private set; }

    /// <summary>
    /// Setzt den Versuchszähler auf 0 (manueller Neustart).
    /// </summary>
    public void Reset()
    {
        Volatile.Write(ref _attempt, 0);
        StableOnlineMeasured = false;
    }

    /// <summary>
    /// Erhöht den Versuchszähler und liefert den neuen Wert.
    /// </summary>
    public int NextAttempt() => Interlocked.Increment(ref _attempt);

    /// <summary>
    /// Ist der Versuch so weit eskaliert, dass der Zustand
    /// <see cref="BacnetConnectionState.Faulted"/> gilt?
    /// </summary>
    /// <param name="attempt">Der Versuchszähler.</param>
    public bool IsFaulted(int attempt) => attempt >= Options.FaultedAfterAttempts;

    /// <summary>
    /// Die Wartezeit für einen Versuch (Basiswert, ohne Jitter).
    /// </summary>
    /// <param name="attempt">Der Versuchszähler (1 = erster Reconnect).</param>
    public TimeSpan BaseDelay(int attempt)
    {
        if (attempt <= 1)
        {
            return Options.ReconnectDelay;
        }

        var ticks = Options.ReconnectDelay.Ticks;
        var factor = Math.Pow(2, Math.Min(attempt - 1, 16));
        var scaled = ticks * factor;

        if (scaled >= Options.MaxReconnectDelay.Ticks)
        {
            return Options.MaxReconnectDelay;
        }

        return TimeSpan.FromTicks((long)scaled);
    }

    /// <summary>
    /// Die tatsächliche Wartezeit für einen Versuch (mit Jitter).
    /// </summary>
    /// <param name="attempt">Der Versuchszähler (1 = erster Reconnect).</param>
    public TimeSpan Delay(int attempt)
    {
        var baseDelay = BaseDelay(attempt);
        var percent = Math.Clamp(Options.ReconnectJitterPercent, 0, 50);

        if (percent == 0)
        {
            return baseDelay;
        }

        // Gleichverteilt in [-1, 1] - daraus wird ±percent.
        var factor = 1.0 + (((_random.NextDouble() * 2.0) - 1.0) * (percent / 100.0));
        var ticks = (long)(baseDelay.Ticks * factor);

        return TimeSpan.FromTicks(Math.Max(0, ticks));
    }

    /// <summary>
    /// Prüft, ob der Backoff nach dieser Online-Phase zurückgesetzt werden darf.
    /// </summary>
    /// <param name="onlineSince">Beginn der laufenden Online-Phase.</param>
    /// <param name="confirmedAccesses">Bestätigte Zugriffe in dieser Phase.</param>
    /// <param name="now">Der aktuelle Zeitpunkt.</param>
    /// <returns><c>true</c>, wenn der Zähler zurückgesetzt werden darf.</returns>
    /// <remarks>
    /// Ein kurzer Erfolg direkt nach dem Öffnen zählt **nicht**: erst nach
    /// <see cref="BacnetMstpOptions.StableOnlineResetAfter"/> ununterbrochener
    /// Online-Zeit **und** mindestens
    /// <see cref="BacnetMstpOptions.StableOnlineResetAfterAccesses"/>
    /// bestätigten Zugriffen gilt der Bus als gesund.
    /// </remarks>
    public bool IsStableOnline(DateTimeOffset onlineSince, int confirmedAccesses, DateTimeOffset now)
        => confirmedAccesses >= Options.StableOnlineResetAfterAccesses
           && now - onlineSince >= Options.StableOnlineResetAfter;

    /// <summary>
    /// Setzt den Zähler zurück, wenn die Online-Phase stabil war.
    /// </summary>
    /// <param name="onlineSince">Beginn der laufenden Online-Phase.</param>
    /// <param name="confirmedAccesses">Bestätigte Zugriffe in dieser Phase.</param>
    /// <param name="now">Der aktuelle Zeitpunkt.</param>
    /// <returns><c>true</c>, wenn zurückgesetzt wurde.</returns>
    public bool ResetIfStable(DateTimeOffset onlineSince, int confirmedAccesses, DateTimeOffset now)
    {
        if (StableOnlineMeasured || !IsStableOnline(onlineSince, confirmedAccesses, now))
        {
            return false;
        }

        Volatile.Write(ref _attempt, 0);
        StableOnlineMeasured = true;
        return true;
    }
}
