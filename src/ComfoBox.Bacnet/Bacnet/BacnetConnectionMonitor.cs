namespace ComfoBox.Bacnet;

/// <summary>
/// Führt den Verbindungszustand des BACnet-Busses.
/// </summary>
/// <remarks>
/// <para>
/// Der Monitor ist die **einzige** Stelle, an der der Verbindungszustand
/// steht. Transport, Client, Polling, Health und Oberfläche lesen ihn; der
/// Transport meldet Portfehler, der Client bestätigte Zugriffe.
/// </para>
/// <para>
/// <b>Warum keine Sperre im Hot-Path?</b> <see cref="CountTx"/> und
/// <see cref="CountRx"/> werden pro Frame aufgerufen und benutzen deshalb nur
/// <see cref="Interlocked"/>. Die Zustandswechsel passieren selten (einmal je
/// Verbindungsversuch) und dürfen eine Sperre nehmen.
/// </para>
/// </remarks>
public sealed class BacnetConnectionMonitor
{
    /// <summary>
    /// Die Anzahl der Einzelfehler, ab der <see cref="BacnetConnectionState.Online"/>
    /// zu <see cref="BacnetConnectionState.Degraded"/> wird.
    /// </summary>
    public const int DefaultDegradedAfterFailures = 3;

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;

    private BacnetConnectionState _state = BacnetConnectionState.Connecting;
    private DateTimeOffset _since;
    private DateTimeOffset? _lastSuccessAt;
    private string? _lastError;
    private string? _lastErrorMessage;
    private DateTimeOffset? _nextRetryAt;
    private int _retryAttempt;
    private int _consecutiveFailures;
    private long _txFrames;
    private long _rxFrames;

    /// <summary>
    /// Erzeugt den Monitor.
    /// </summary>
    /// <param name="timeProvider">Die Zeitquelle (für Tests austauschbar).</param>
    public BacnetConnectionMonitor(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _since = _timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Die Anzahl der Einzelfehler, ab der der Zustand <c>degraded</c> wird.
    /// </summary>
    public int DegradedAfterFailures { get; init; } = DefaultDegradedAfterFailures;

    /// <summary>
    /// Wird ausgelöst, wenn sich der Zustand **ändert**.
    /// </summary>
    /// <remarks>
    /// Reine Zähler- und Fehlertext-Änderungen lösen kein Ereignis aus: das
    /// Polling und die Health-Meldung reagieren nur auf Zustandswechsel.
    /// </remarks>
    public event EventHandler<BacnetStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Die aktuelle Zeit des Monitors.
    /// </summary>
    public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();

    /// <summary>
    /// Der aktuelle Zustand.
    /// </summary>
    public BacnetConnectionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Der aktuelle Schnappschuss.
    /// </summary>
    public BacnetConnectionStatus Status
    {
        get
        {
            lock (_sync)
            {
                return Snapshot();
            }
        }
    }

    /// <summary>
    /// Ist der Bus nachweislich erreichbar (und darf gepollt werden)?
    /// </summary>
    public bool IsPollable => Status.IsPollable;

    /// <summary>
    /// Setzt den Zustand.
    /// </summary>
    /// <param name="state">Der neue Zustand.</param>
    /// <param name="errorCode">Der Fehlercode (oder <c>null</c>).</param>
    /// <param name="errorMessage">Die Meldung (oder <c>null</c>).</param>
    /// <param name="nextRetryAt">Der nächste Versuch (oder <c>null</c>).</param>
    /// <param name="retryAttempt">Der Versuchszähler (oder <c>null</c> = unverändert).</param>
    public void SetState(
        BacnetConnectionState state,
        string? errorCode = null,
        string? errorMessage = null,
        DateTimeOffset? nextRetryAt = null,
        int? retryAttempt = null)
    {
        BacnetStateChangedEventArgs? changed = null;

        lock (_sync)
        {
            var previous = _state;

            if (previous != state)
            {
                _state = state;
                _since = _timeProvider.GetUtcNow();
                _consecutiveFailures = 0;
            }

            _lastError = errorCode;
            _lastErrorMessage = errorMessage;
            _nextRetryAt = nextRetryAt;

            if (retryAttempt is not null)
            {
                _retryAttempt = retryAttempt.Value;
            }

            if (previous != state)
            {
                changed = new BacnetStateChangedEventArgs(previous, state, errorMessage);
            }
        }

        if (changed is not null)
        {
            StateChanged?.Invoke(this, changed);
        }
    }

    /// <summary>
    /// Vermerkt einen bestätigten Buszugriff.
    /// </summary>
    /// <remarks>
    /// Ein Erfolg führt <see cref="BacnetConnectionState.Degraded"/> zurück
    /// nach <see cref="BacnetConnectionState.Online"/> - ohne Neustart und
    /// ohne Portwechsel.
    /// </remarks>
    public void ReportSuccess()
    {
        BacnetStateChangedEventArgs? changed = null;

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();

            _lastSuccessAt = now;
            _consecutiveFailures = 0;
            _lastError = null;
            _lastErrorMessage = null;

            if (_state == BacnetConnectionState.Degraded)
            {
                _state = BacnetConnectionState.Online;
                _since = now;
                _nextRetryAt = null;
                _retryAttempt = 0;

                changed = new BacnetStateChangedEventArgs(
                    BacnetConnectionState.Degraded,
                    BacnetConnectionState.Online,
                    "Der BACnet-Bus ist wieder erreichbar.");
            }
        }

        if (changed is not null)
        {
            StateChanged?.Invoke(this, changed);
        }
    }

    /// <summary>
    /// Vermerkt einen fehlgeschlagenen Buszugriff.
    /// </summary>
    /// <param name="code">Der kurze Fehlercode, z. B. <c>timeout</c>.</param>
    /// <param name="message">Die menschenlesbare Meldung.</param>
    /// <remarks>
    /// Außerhalb von <see cref="BacnetConnectionState.Online"/> ändert ein
    /// Fehler den Zustand nicht: im Backoff ist ein weiterer Fehler keine neue
    /// Information, und <see cref="BacnetConnectionState.Connecting"/> wird
    /// von der Probe bewertet.
    /// </remarks>
    public void ReportFailure(string code, string message)
    {
        BacnetStateChangedEventArgs? changed = null;

        lock (_sync)
        {
            _lastError = code;
            _lastErrorMessage = message;

            if (_state == BacnetConnectionState.Online)
            {
                _consecutiveFailures++;

                if (_consecutiveFailures >= DegradedAfterFailures)
                {
                    _state = BacnetConnectionState.Degraded;
                    _since = _timeProvider.GetUtcNow();

                    changed = new BacnetStateChangedEventArgs(
                        BacnetConnectionState.Online,
                        BacnetConnectionState.Degraded,
                        message);
                }
            }
        }

        if (changed is not null)
        {
            StateChanged?.Invoke(this, changed);
        }
    }

    /// <summary>
    /// Zählt einen gesendeten Busframe.
    /// </summary>
    public void CountTx() => Interlocked.Increment(ref _txFrames);

    /// <summary>
    /// Zählt einen empfangenen Busframe.
    /// </summary>
    public void CountRx() => Interlocked.Increment(ref _rxFrames);

    /// <summary>
    /// Setzt den Fehlertext, ohne den Zustand zu ändern.
    /// </summary>
    /// <param name="code">Der kurze Fehlercode.</param>
    /// <param name="message">Die Meldung.</param>
    /// <remarks>
    /// Wird beim Ausschalten benutzt: der Zustand ist bewusst
    /// <see cref="BacnetConnectionState.Disabled"/>, die Meldung erklärt warum.
    /// </remarks>
    public void SetError(string code, string message)
    {
        lock (_sync)
        {
            _lastError = code;
            _lastErrorMessage = message;
        }
    }

    /// <summary>
    /// Setzt den Versuchszähler, ohne den Zustand zu ändern.
    /// </summary>
    /// <param name="attempt">Der neue Versuchszähler.</param>
    /// <remarks>
    /// Wird beim stabilen Online-Reset benutzt: der Backoff beginnt danach
    /// wieder bei 5 s (ADR-016, E2).
    /// </remarks>
    public void SetRetryAttempt(int attempt)
    {
        lock (_sync)
        {
            _retryAttempt = attempt;
        }
    }

    /// <summary>
    /// Erzeugt den Schnappschuss (Aufrufer hält die Sperre).
    /// </summary>
    private BacnetConnectionStatus Snapshot() => new()
    {
        State = _state,
        Since = _since,
        LastSuccessAt = _lastSuccessAt,
        LastError = _lastError,
        LastErrorMessage = _lastErrorMessage,
        NextRetryAt = _nextRetryAt,
        RetryAttempt = _retryAttempt,
        TxFrames = Interlocked.Read(ref _txFrames),
        RxFrames = Interlocked.Read(ref _rxFrames),
    };
}
