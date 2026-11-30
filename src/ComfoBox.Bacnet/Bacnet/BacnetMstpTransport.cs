using System.Collections.Concurrent;
using ComfoBox.Bacnet.Serialize;
using ComfoBox.Bacnet.Serial;
using Microsoft.Extensions.Logging;

namespace ComfoBox.Bacnet;

/// <summary>
/// BACnet-Transport über eine serielle MS/TP-Schnittstelle.
/// </summary>
/// <remarks>
/// <para>
/// Der Transport besitzt den MS/TP-Zustandsautomaten
/// (<see cref="MstpStateMachine"/>) und verwaltet dessen Lebenszyklus:
/// Port öffnen, Ring aufbauen, Probe, bei Portfehler schließen und mit
/// gestaffeltem Backoff neu verbinden.
/// </para>
/// <para>
/// <b>Busruhe (ADR-016):</b> Außerhalb von
/// <see cref="BacnetConnectionState.Connecting"/>,
/// <see cref="BacnetConnectionState.Online"/> und
/// <see cref="BacnetConnectionState.Degraded"/> verlässt kein
/// Anwendungsframe den Prozess. <see cref="SendAsync"/> lehnt sonst sofort mit
/// <see cref="BacnetTransportResults.Disconnected"/> ab, und
/// <see cref="ClosePort"/> leert die Warteschlange.
/// </para>
/// <para>
/// Der Zustandsautomat läuft auf einem eigenen Thread mit
/// <see cref="TaskCreationOptions.LongRunning"/>. Das ist für MS/TP zwingend,
/// weil der Token-Ring unabhängig vom Anwendungs-Takt bedient werden muss.
/// Das Legacy nutzte dafür einen Thread mit
/// <c>ThreadPriority.Highest</c> - das ist hier bewusst nicht übernommen
/// (Befund A23): Eine hohe Priorität beeinträchtigt den Rest des Systems.
/// </para>
/// </remarks>
public sealed class BacnetMstpTransport : IBacnetTransport
{
    /// <summary>Fehlercode, wenn ein Frame nicht rechtzeitig übertragen wurde.</summary>
    public const int TimeoutErrorCode = -BacnetTransportResults.Timeout;

    private readonly ILogger<BacnetMstpTransport> _logger;
    private readonly ISerialPortFactory _portFactory;
    private readonly BacnetMstpOptions _options;
    private readonly IMstpObserver? _observer;
    private readonly BacnetConnectionMonitor _monitor;
    private readonly BacnetReconnectPolicy _policy;
    private readonly ConcurrentQueue<MstpOutboundFrame> _sendQueue = new();
    private readonly HashSet<MstpOutboundFrame> _outstanding = [];
    private readonly object _outstandingLock = new();
    private readonly object _stableLock = new();

    /// <summary>Beginn der laufenden Online-Phase (für den Backoff-Reset).</summary>
    private DateTimeOffset _onlineSince;

    /// <summary>Bestätigte Zugriffe in der laufenden Online-Phase.</summary>
    private int _confirmedAccesses;

    /// <summary>
    /// Signalisiert dem Verbindungs-Thread, dass er den Wartezeitraum
    /// abbrechen und den Port **sofort** neu öffnen soll.
    /// </summary>
    /// <remarks>
    /// Ohne dieses Signal wartet der Thread nach einem Portfehler den Backoff
    /// ab, bevor er den Port neu öffnet. Nach einem Portwechsel aus der
    /// Oberfläche heraus soll das aber sofort passieren.
    /// </remarks>
    private readonly SemaphoreSlim _reconnectSignal = new(0, 1);

    /// <summary>
    /// Zählt die angeforderten Neuaufbauten.
    /// </summary>
    /// <remarks>
    /// Das Signal (<see cref="_reconnectSignal"/>) allein genügt nicht: Wird
    /// ein Neuaufbau angefordert, <b>während</b> der Verbindungs-Thread den
    /// Port gerade erzeugt und öffnet, läuft <see cref="ClosePort"/> ins Leere
    /// (es ist noch kein Port gesetzt) - der Zustandsautomat arbeitet danach
    /// auf einem Port, den niemand mehr schließt, und die Anforderung wäre
    /// verloren. Der Zähler macht sie deshalb <b>gemerkt</b>: Nach dem Öffnen
    /// wird geprüft, ob seither ein Neuaufbau kam.
    /// </remarks>
    private int _reconnectGeneration;

    private CancellationTokenSource? _shutdown;
    private Task? _runner;
    private ISerialPort? _port;

    /// <summary>
    /// Erzeugt den Transport.
    /// </summary>
    /// <param name="portFactory">Erzeugt die serielle Schnittstelle.</param>
    /// <param name="options">Konfiguration.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="observer">
    /// Optionaler Beobachter für die Bus-Analyse. Er wird im Hot-Path des
    /// Tokens aufgerufen und darf dort weder allokieren noch loggen.
    /// </param>
    /// <param name="monitor">
    /// Der Verbindungszustand (oder <c>null</c> - dann führt der Transport
    /// einen eigenen). Der Gateway übergibt seinen Monitor, damit Status,
    /// Health und Polling denselben Zustand sehen.
    /// </param>
    public BacnetMstpTransport(
        ISerialPortFactory portFactory,
        BacnetMstpOptions options,
        ILogger<BacnetMstpTransport> logger,
        IMstpObserver? observer = null,
        BacnetConnectionMonitor? monitor = null)
    {
        ArgumentNullException.ThrowIfNull(portFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _portFactory = portFactory;
        _options = options;
        _logger = logger;
        _observer = observer;
        _monitor = monitor ?? new BacnetConnectionMonitor();
        _policy = new BacnetReconnectPolicy(options);
    }

    /// <summary>
    /// Wird ausgelöst, wenn ein Frame von der Gegenseite empfangen wurde.
    /// </summary>
    /// <remarks>
    /// Der Puffer enthält die Nutzdaten ohne MS/TP-Header (NPDU beginnt bei
    /// Index 0). Der Puffer gehört dem Aufrufer und wird nicht wiederverwendet.
    /// </remarks>
    public event EventHandler<BacnetFrameReceivedEventArgs>? FrameReceived;

    /// <summary>
    /// Der Verbindungszustand des Busses.
    /// </summary>
    public BacnetConnectionMonitor Monitor => _monitor;

    /// <summary>
    /// Die Probe nach dem Öffnen des Ports.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Das Öffnen des Ports ist **kein** Beweis, dass der Bus funktioniert.
    /// Der Client prüft deshalb mit einem <c>WhoIs</c> und einer bestätigten
    /// <c>ReadProperty</c>, ob die ComfoBox antwortet.
    /// </para>
    /// <para>
    /// Ohne Probe gilt der Bus nach dem Öffnen als verbunden. Das ist nur für
    /// Tests und den Verbindungstest des Setup-Assistenten gedacht - der
    /// Gateway setzt die Probe immer.
    /// </para>
    /// </remarks>
    public Func<CancellationToken, Task<bool>>? Probe { get; set; }

    /// <inheritdoc />
    public BacnetAddressTypes Type => BacnetAddressTypes.MSTP;

    /// <inheritdoc />
    public int HeaderLength => MSTP.MSTP_HEADER_LENGTH;

    /// <inheritdoc />
    public int MaxBufferLength => 502;

    /// <inheritdoc />
    public BacnetMaxAdpu MaxAdpuLength => MSTP.MSTP_MAX_APDU;

    /// <inheritdoc />
    public byte MaxInfoFrames
    {
        get => _options.MaxInfoFrames;
        set => throw new NotSupportedException(
            "MaxInfoFrames ist zur Konfigurationszeit festgelegt und kann zur Laufzeit nicht geändert werden.");
    }

    /// <summary>
    /// Ist der Port aktuell geöffnet?
    /// </summary>
    /// <remarks>
    /// <b>Nicht</b> gleichbedeutend mit „die ComfoBox antwortet" - dafür ist
    /// <see cref="BacnetConnectionMonitor.State"/> zuständig.
    /// </remarks>
    public bool IsConnected => _port is { IsOpen: true };

    /// <inheritdoc />
    public BacnetAddress GetBroadcastAddress() =>
        new(BacnetAddressTypes.MSTP, 0xFFFF, new byte[] { 0xFF });

    /// <inheritdoc />
    public void Start()
    {
        if (_runner is not null)
        {
            throw new InvalidOperationException("Der Transport läuft bereits.");
        }

        _shutdown = new CancellationTokenSource();
        _runner = Task.Factory.StartNew(
            () => RunAsync(_shutdown.Token),
            _shutdown.Token,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).Unwrap();

        _logger.LogInformation(
            "MS/TP-Transport gestartet: Station {ThisStation}",
            _options.ThisStation);
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        if (_shutdown is null)
        {
            return;
        }

        await _shutdown.CancelAsync().ConfigureAwait(false);

        if (_runner is not null)
        {
            var finished = await Task.WhenAny(_runner, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            if (finished != _runner)
            {
                // Der Zustandsautomat blockiert noch im Lesevorgang - Port
                // schließen, damit der Lesevorgang abbrechen kann.
                ClosePort();

                await Task.WhenAny(_runner, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            }
        }

        _runner = null;
        _shutdown.Dispose();
        _shutdown = null;

        _logger.LogInformation("MS/TP-Transport gestoppt.");
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Der Port wird geschlossen - die Schleife <see cref="RunAsync"/> öffnet
    /// ihn sofort neu. Das beendet den Zustandsautomaten: der nächste
    /// Lesevorgang schlägt fehl, der Automat meldet einen Portfehler.
    /// </para>
    /// <para>
    /// Die Wartezeit des Backoffs wird dabei **abgebrochen** und der
    /// Versuchszähler auf 0 gesetzt - ein manueller Neustart soll nicht auf
    /// die Reset-Regel warten (ADR-016, E2).
    /// </para>
    /// </remarks>
    public void RequestReconnect()
    {
        _logger.LogInformation("Ein Neuaufbau der seriellen Schnittstelle wurde angefordert.");

        _policy.Reset();

        // Zuerst zählen: Ein Port, der gerade geöffnet wird, erkennt die
        // Erhöhung direkt nach dem Öffnen und wird sofort wieder verworfen.
        // Ohne diesen Zähler ginge die Anforderung genau dann verloren, wenn
        // ClosePort noch keinen Port vorfindet (er wird erst angelegt).
        Interlocked.Increment(ref _reconnectGeneration);

        ClosePort();

        _monitor.SetState(
            BacnetConnectionState.Connecting,
            errorCode: null,
            errorMessage: null,
            nextRetryAt: null,
            retryAttempt: 0);

        // Der Verbindungs-Thread darf den Backoff abbrechen.
        SignalReconnect();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Der Erfolg zählt für die Reset-Regel des Backoffs: erst nach
    /// <see cref="BacnetMstpOptions.StableOnlineResetAfter"/> mit mindestens
    /// <see cref="BacnetMstpOptions.StableOnlineResetAfterAccesses"/>
    /// bestätigten Zugriffen wird der Versuchszähler zurückgesetzt. Ein
    /// kurzer Erfolg direkt nach dem Öffnen zählt **nicht** (Befund B1).
    /// </remarks>
    public void ReportBusSuccess()
    {
        _monitor.ReportSuccess();

        int accesses;
        DateTimeOffset onlineSince;

        lock (_stableLock)
        {
            accesses = ++_confirmedAccesses;
            onlineSince = _onlineSince;
        }

        if (accesses < 2 || !_monitor.IsPollable)
        {
            return;
        }

        if (_policy.ResetIfStable(onlineSince, accesses, _monitor.UtcNow))
        {
            _monitor.SetRetryAttempt(0);

            _logger.LogInformation(
                "Der Bus war mindestens {Seconds} s stabil online ({Accesses} bestätigte Zugriffe) - "
                + "der Reconnect-Zähler wurde zurückgesetzt.",
                _options.StableOnlineResetAfter.TotalSeconds,
                accesses);
        }
    }

    /// <inheritdoc />
    public void ReportBusFailure(string code, string message) => _monitor.ReportFailure(code, message);

    /// <inheritdoc />
    public async Task<int> SendAsync(
        byte[] buffer,
        int offset,
        int dataLength,
        BacnetAddress address,
        bool waitForTransmission,
        int timeout,
        CancellationToken cancellationToken,
        bool isProbe = false)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(address);

        if (address.adr is null || address.adr.Length == 0)
        {
            throw new BacnetException("Die Zieladresse enthält keine MAC-Adresse.");
        }

        // Busruhe: außerhalb von Connecting/Online/Degraded wird nichts
        // eingereiht. Während des Verbindungsaufbaus ist nur die Probe
        // erlaubt - sonst ginge ein Schwall veralteter Anfragen auf den Bus.
        var state = _monitor.State;
        if (!IsSendAllowed(state, isProbe))
        {
            _logger.LogDebug(
                "Frame verworfen: Der Bus ist im Zustand {State} (Ziel {Address}, Probe: {IsProbe}).",
                state,
                address.adr[0],
                isProbe);

            return BacnetTransportResults.Disconnected;
        }

        // Der Frame-Typ richtet sich danach, ob eine Antwort erwartet wird.
        var function = NPDU.DecodeFunction(buffer, offset);
        var frameType = (function & BacnetNpduControls.ExpectingReply) == BacnetNpduControls.ExpectingReply
            ? BacnetMstpFrameTypes.FRAME_TYPE_BACNET_DATA_EXPECTING_REPLY
            : BacnetMstpFrameTypes.FRAME_TYPE_BACNET_DATA_NOT_EXPECTING_REPLY;

        // Vor den Nutzdaten wird Platz für den MS/TP-Header reserviert
        // (8 Byte), dahinter folgen die Nutzdaten und die zwei CRC-Bytes.
        var frame = new byte[dataLength + MSTP.MSTP_HEADER_LENGTH + 2];
        Array.Copy(buffer, offset, frame, MSTP.MSTP_HEADER_LENGTH, dataLength);

        var outbound = new MstpOutboundFrame(frameType, address.adr[0], frame, dataLength, waitForTransmission);

        if (waitForTransmission)
        {
            lock (_outstandingLock)
            {
                _outstanding.Add(outbound);
            }
        }

        _sendQueue.Enqueue(outbound);
        _monitor.CountTx();

        if (!waitForTransmission)
        {
            // Kein Eintrag in _outstanding: der Frame wird nicht beobachtet
            // und darf dort nicht liegen bleiben (Befund B3).
            return dataLength;
        }

        try
        {
            await outbound.Sent.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return BacnetTransportResults.Timeout;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Der Frame wurde verworfen, weil der Port geschlossen wurde -
            // das ist ein Verbindungsabbruch, keine Stornierung des Aufrufers.
            _monitor.ReportFailure(
                "disconnected",
                "Der BACnet-Port wurde während des Sendens geschlossen.");

            return BacnetTransportResults.Disconnected;
        }
        catch (BacnetException)
        {
            _monitor.ReportFailure("write_failed", "Der MS/TP-Frame konnte nicht geschrieben werden.");
            return BacnetTransportResults.WriteError;
        }
        finally
        {
            lock (_outstandingLock)
            {
                _outstanding.Remove(outbound);
            }
        }

        return dataLength;
    }

    /// <inheritdoc />
    public async Task<bool> WaitForAllTransmitsAsync(int timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);

        while (true)
        {
            MstpOutboundFrame[] pending;
            lock (_outstandingLock)
            {
                pending = _outstanding.ToArray();
            }

            if (pending.Length == 0)
            {
                return true;
            }

            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0)
            {
                return false;
            }

            var allSent = Task.WhenAll(pending.Select(f => f.Sent.Task));
            var finished = await Task.WhenAny(
                allSent,
                Task.Delay(remaining, cancellationToken)).ConfigureAwait(false);

            if (finished != allSent)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();

        DrainQueue();

        _reconnectSignal.Dispose();
    }

    /// <summary>
    /// Darf ein Frame im angegebenen Zustand gesendet werden?
    /// </summary>
    /// <param name="state">Der Verbindungszustand.</param>
    /// <param name="isProbe">Gehört der Frame zur Probe?</param>
    /// <remarks>
    /// Ohne Probe (Tests, Verbindungstest des Assistenten) ist der
    /// Verbindungsaufbau nicht bewacht - dann sind auch im Zustand
    /// <see cref="BacnetConnectionState.Connecting"/> alle Frames erlaubt.
    /// Der Gateway setzt die Probe immer.
    /// </remarks>
    private bool IsSendAllowed(BacnetConnectionState state, bool isProbe) => state switch
    {
        BacnetConnectionState.Online or BacnetConnectionState.Degraded => true,
        BacnetConnectionState.Connecting => isProbe || Probe is null,
        _ => false,
    };

    /// <summary>
    /// Führt den Zustandsautomaten aus und verbindet ihn bei Portfehlern neu.
    /// </summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // Der Stand **vor** dem Öffnen: Kommt die Anforderung während des
            // Öffnens, ist dieser Port bereits veraltet.
            var generation = Volatile.Read(ref _reconnectGeneration);

            _monitor.SetState(
                BacnetConnectionState.Connecting,
                nextRetryAt: null,
                retryAttempt: _policy.Attempt);

            Task<bool>? machine = null;

            try
            {
                var port = _portFactory.Create();
                _port = port;

                port.Open();
                _logger.LogInformation(
                    "Serielle Schnittstelle geöffnet: {Port} @ {BaudRate}",
                    port.PortName,
                    _options.Serial.BaudRate);

                if (Volatile.Read(ref _reconnectGeneration) != generation)
                {
                    // Die Anforderung kam, während der Port geöffnet wurde -
                    // ClosePort lief ins Leere. Der Port kann deshalb noch den
                    // alten Namen tragen: verwerfen und sofort neu öffnen.
                    _logger.LogInformation(
                        "Neuaufbau während des Öffnens angefordert - der Port wird sofort ersetzt.");

                    continue;
                }

                machine = StartStateMachine(port, cancellationToken);

                // Das Öffnen ist kein Beweis: erst die Probe macht den Bus
                // „Online" (ADR-016, E3).
                if (!await RunProbeAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    _monitor.SetError(
                        "probe_timeout",
                        $"Die ComfoBox hat innerhalb von {_options.ProbeTimeout.TotalSeconds:0} s nicht geantwortet.");

                    _logger.LogWarning(
                        "Die Probe ist fehlgeschlagen - der Port wird geschlossen und der Reconnect "
                        + "mit gestaffeltem Backoff versucht.");
                }
                else
                {
                    // Warten, bis der Ring endet - oder bis der Bus
                    // verstummt.
                    await WaitForBusAsync(machine, cancellationToken).ConfigureAwait(false);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _monitor.SetError("port_error", $"Der serielle Port ist nicht nutzbar: {ex.Message}");
                _logger.LogError(ex, "Fehler beim Betrieb der seriellen Schnittstelle.");
            }
            finally
            {
                ClosePort();

                // Der Zustandsautomat endet, sobald der Port zu ist. Ohne
                // dieses Warten liefe der nächste Versuch parallel zu einem
                // noch laufenden Automaten.
                if (machine is not null)
                {
                    await WaitForMachineAsync(machine).ConfigureAwait(false);
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var attempt = _policy.NextAttempt();
            var delay = _policy.Delay(attempt);
            var nextRetryAt = _monitor.UtcNow + delay;
            var state = _policy.IsFaulted(attempt)
                ? BacnetConnectionState.Faulted
                : BacnetConnectionState.Backoff;

            var status = _monitor.Status;
            _monitor.SetState(
                state,
                status.LastError ?? "port_error",
                status.LastErrorMessage ?? "Der BACnet-Bus ist nicht erreichbar.",
                nextRetryAt,
                attempt);

            _logger.LogWarning(
                "Der MS/TP-Zustandsautomat wurde beendet - Reconnect in {Delay} (Versuch {Attempt}).",
                delay,
                attempt);

            // Der Backoff bricht bei einem angeforderten Neuaufbau sofort ab.
            if (!await WaitForReconnectAsync(delay, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    /// <summary>
    /// Startet den MS/TP-Zustandsautomaten auf einem eigenen Thread.
    /// </summary>
    private Task<bool> StartStateMachine(ISerialPort port, CancellationToken cancellationToken)
    {
        var machine = new MstpStateMachine(
            port,
            _options,
            _sendQueue,
            OnFrameReceived,
            _logger,
            _observer);

        return Task.Factory.StartNew(
            () => machine.Run(cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Führt die Probe nach dem Öffnen des Ports aus.
    /// </summary>
    /// <returns><c>true</c>, wenn die ComfoBox geantwortet hat.</returns>
    private async Task<bool> RunProbeAsync(CancellationToken cancellationToken)
    {
        var probe = Probe;

        if (probe is null)
        {
            // Ohne Probe (Tests, Verbindungstest des Assistenten) gilt der
            // Bus nach dem Öffnen als verbunden.
            MarkOnline();
            return true;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.ProbeTimeout);

        bool answered;

        try
        {
            answered = await probe(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            answered = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Die Verbindungsprobe ist mit einem Fehler beendet.");
            answered = false;
        }

        if (!answered)
        {
            return false;
        }

        MarkOnline();

        _logger.LogInformation(
            "Die Probe war erfolgreich - der BACnet-Bus ist online (Station {ThisStation}).",
            _options.ThisStation);

        return true;
    }

    /// <summary>
    /// Vermerkt den erfolgreichen Verbindungsaufbau.
    /// </summary>
    private void MarkOnline()
    {
        lock (_stableLock)
        {
            // Die Probe ist der erste bestätigte Zugriff der Online-Phase.
            _onlineSince = _monitor.UtcNow;
            _confirmedAccesses = 1;
        }

        // Der Beweis ist da: ab jetzt darf der Anwendungs-Takt senden.
        _monitor.ReportSuccess();
        _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);
    }

    /// <summary>
    /// Wartet, bis der Ring endet oder der Bus verstummt.
    /// </summary>
    private async Task WaitForBusAsync(Task<bool> machine, CancellationToken cancellationToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watchdog = WatchBusSilenceAsync(silence.Token);

        var finished = await Task.WhenAny(machine, watchdog).ConfigureAwait(false);

        await silence.CancelAsync().ConfigureAwait(false);

        if (finished == watchdog)
        {
            // Bus verstummt: der Aufrufer schließt den Port und beendet damit
            // den Automaten.
            if (!cancellationToken.IsCancellationRequested)
            {
                _monitor.SetError(
                    "bus_silence",
                    $"Seit {_options.BusSilenceTimeout.TotalSeconds:0} s kein bestätigter Buszugriff.");

                _logger.LogWarning(
                    "Seit {Timeout} kein bestätigter Buszugriff - der Port wird geschlossen.",
                    _options.BusSilenceTimeout);
            }

            return;
        }

        var faulted = await machine.ConfigureAwait(false);
        if (faulted && !cancellationToken.IsCancellationRequested)
        {
            _monitor.SetError("port_error", "Der MS/TP-Zustandsautomat wurde wegen eines Portfehlers beendet.");
            _logger.LogError("Der MS/TP-Zustandsautomat wurde wegen eines Portfehlers beendet.");
        }
    }

    /// <summary>
    /// Meldet, wenn der Bus zu lange ohne bestätigten Zugriff ist.
    /// </summary>
    private async Task WatchBusSilenceAsync(CancellationToken cancellationToken)
    {
        var timeout = _options.BusSilenceTimeout;

        if (timeout <= TimeSpan.Zero)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return;
        }

        var interval = TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(50, timeout.TotalMilliseconds / 10)));

        while (true)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);

            var status = _monitor.Status;
            if (!status.IsPollable)
            {
                // Der Zustand hat sich geändert - die Bewertung ist nicht mehr
                // unsere Aufgabe.
                return;
            }

            var last = status.LastSuccessAt;
            if (last is not null && _monitor.UtcNow - last.Value > timeout)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Wartet auf das Ende des Zustandsautomaten, ohne eine Ausnahme zu werfen.
    /// </summary>
    private async Task WaitForMachineAsync(Task<bool> machine)
    {
        try
        {
            await machine.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Der MS/TP-Zustandsautomat wurde nicht rechtzeitig beendet.");
        }
        catch (OperationCanceledException)
        {
            // Der Automat wurde beendet - das ist der Normalfall.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Der MS/TP-Zustandsautomat ist mit einem Fehler beendet.");
        }
    }

    /// <summary>
    /// Wartet auf das Ende des Backoffs - oder auf einen angeforderten
    /// Neuaufbau.
    /// </summary>
    /// <param name="delay">Die Wartezeit des Backoffs.</param>
    /// <param name="cancellationToken">Abbruchsignal.</param>
    /// <returns>
    /// <c>true</c>, wenn weitergearbeitet werden soll; <c>false</c>, wenn der
    /// Transport beendet wird.
    /// </returns>
    private async Task<bool> WaitForReconnectAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(delay);

        try
        {
            await _reconnectSignal.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Der Timeout ist der normale Fall (Backoff). Nur eine echte
            // Abbruch-Anforderung beendet den Transport.
            return !cancellationToken.IsCancellationRequested;
        }

        return !cancellationToken.IsCancellationRequested;
    }

    /// <summary>
    /// Signalisiert dem Verbindungs-Thread den sofortigen Neuaufbau.
    /// </summary>
    private void SignalReconnect()
    {
        if (_runner is null)
        {
            // Kein Verbindungs-Thread - das Signal würde beim nächsten Start
            // einen Backoff überspringen, den es nie gab.
            return;
        }

        try
        {
            if (_reconnectSignal.CurrentCount == 0)
            {
                _reconnectSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Ein Signal ist bereits gesetzt - das genügt.
        }
    }

    /// <summary>
    /// Schließt den Port, leert die Warteschlange und beendet offene Sends.
    /// </summary>
    /// <remarks>
    /// <b>Kein Frame überlebt einen Verbindungsabbruch:</b> sonst ginge nach
    /// dem Reconnect ein Schwall veralteter Anfragen auf den Bus (Befund B2).
    /// </remarks>
    private void ClosePort()
    {
        DrainQueue();

        var port = Interlocked.Exchange(ref _port, null);
        if (port is null)
        {
            return;
        }

        try
        {
            port.Close();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fehler beim Schließen der seriellen Schnittstelle.");
        }
        finally
        {
            port.Dispose();
        }
    }

    /// <summary>
    /// Leert die Sende-Warteschlange und storniert alle offenen Sends.
    /// </summary>
    private void DrainQueue()
    {
        MstpOutboundFrame[] pending;
        lock (_outstandingLock)
        {
            pending = [.. _outstanding];
            _outstanding.Clear();
        }

        foreach (var frame in pending)
        {
            frame.Sent.TrySetCanceled();
        }

        while (_sendQueue.TryDequeue(out var queued))
        {
            if (queued.ExpectWrittenAcknowledgement)
            {
                queued.Sent.TrySetCanceled();
            }
        }
    }

    /// <summary>
    /// Leitet einen empfangenen Frame an die höhere Schicht weiter.
    /// </summary>
    private void OnFrameReceived(byte[] payload, BacnetAddress remoteAddress)
    {
        _monitor.CountRx();
        FrameReceived?.Invoke(this, new BacnetFrameReceivedEventArgs(payload, remoteAddress));
    }
}
