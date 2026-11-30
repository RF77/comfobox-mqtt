using System.Text.Json.Nodes;
using ComfoBox.Bacnet;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Health;
using Microsoft.Extensions.Options;

namespace ComfoBox.Gateway.Bacnet;

/// <summary>
/// Führt den BACnet-Verbindungszustand des Gateways.
/// </summary>
/// <remarks>
/// <para>
/// Der Controller ist die **eine** Stelle, die Zustand, Versuchszähler,
/// <c>nextRetryAt</c> und die Persistenz von <c>Bacnet:Enabled</c> führt
/// (→ ADR-016, E1). Polling, Health, REST-Status und MQTT lesen hier.
/// </para>
/// <para>
/// Der Transport meldet Portfehler über den
/// <see cref="BacnetConnectionMonitor"/> (er kennt das Gateway nicht),
/// bestätigte Zugriffe meldet der <see cref="BacnetClient"/>. Der Controller
/// übersetzt die Zustandswechsel in Health, Log und das Aussetzen/Einschalten.
/// </para>
/// <para>
/// <b>Busruhe:</b> Bei <c>Bacnet:Enabled=false</c> ist der Client gestoppt -
/// der Port ist zu, es wird nicht gepollt, und es verlässt kein Frame den
/// Prozess. Der Zustand überlebt einen Neustart, weil er in der
/// <c>config.json</c> steht.
/// </para>
/// </remarks>
public sealed class BacnetConnectionController : IHostedService, IDisposable
{
    /// <summary>
    /// Der Name der Komponente im Health-Report.
    /// </summary>
    public const string HealthComponentName = "Bacnet";

    /// <summary>
    /// Der Schlüssel der Einstellung in der <c>config.json</c>.
    /// </summary>
    public const string EnabledKey = "Enabled";

    private readonly IBacnetClient _client;
    private readonly BacnetConnectionMonitor _monitor;
    private readonly ConfigStore _config;
    private readonly IHealthReporter _health;
    private readonly IValueCache _cache;
    private readonly IErrorCollector _errors;
    private readonly BacnetOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BacnetConnectionController> _logger;

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _changeSignal = new(0, 1);

    private bool _clientStarted;
    private bool _disposed;

    /// <summary>
    /// Erzeugt den Controller.
    /// </summary>
    /// <param name="client">Der BACnet-Client.</param>
    /// <param name="monitor">Der Verbindungszustand.</param>
    /// <param name="config">Die persistente Konfiguration.</param>
    /// <param name="health">Der Health-Reporter.</param>
    /// <param name="cache">Der Wert-Cache (wird beim Aussetzen stale).</param>
    /// <param name="errors">Die Fehler-Senke.</param>
    /// <param name="options">Die BACnet-Einstellungen.</param>
    /// <param name="timeProvider">Die Zeitquelle.</param>
    /// <param name="logger">Logger.</param>
    public BacnetConnectionController(
        IBacnetClient client,
        BacnetConnectionMonitor monitor,
        ConfigStore config,
        IHealthReporter health,
        IValueCache cache,
        IErrorCollector errors,
        IOptions<BacnetOptions> options,
        TimeProvider timeProvider,
        ILogger<BacnetConnectionController> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _client = client;
        _monitor = monitor;
        _config = config;
        _health = health;
        _cache = cache;
        _errors = errors;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;

        Enabled = _options.Enabled;
    }

    /// <summary>
    /// Der Verbindungszustand.
    /// </summary>
    public BacnetConnectionMonitor Monitor => _monitor;

    /// <summary>
    /// Der aktuelle Schnappschuss des Zustands.
    /// </summary>
    public BacnetConnectionStatus Status => _monitor.Status;

    /// <summary>
    /// Ist BACnet aktiviert?
    /// </summary>
    public bool Enabled { get; private set; }

    /// <summary>
    /// Ist der Bus nachweislich erreichbar (und darf gepollt werden)?
    /// </summary>
    public bool IsPollable => Enabled && _monitor.IsPollable;

    /// <summary>
    /// Ist der Bus im Zustand <see cref="BacnetConnectionState.Online"/>?
    /// </summary>
    public bool IsOnline => Enabled && _monitor.State == BacnetConnectionState.Online;

    /// <summary>
    /// Wird bei jedem Zustandswechsel ausgelöst.
    /// </summary>
    public event EventHandler<BacnetStateChangedEventArgs>? StateChanged;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _monitor.StateChanged += OnMonitorStateChanged;

        Enabled = ReadEnabled();

        if (_options.Simulation)
        {
            // Kein Port, kein Ring, kein Backoff: die Simulation ist immer
            // erreichbar. Ohne diesen Zweig bliebe der Zustand „Connecting"
            // und das Polling würde nie starten.
            _client.Start();
            _clientStarted = true;
            _monitor.ReportSuccess();
            _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

            _logger.LogInformation("Der simulierte BACnet-Client ist online (kein Port, kein MS/TP-Ring).");
            return Task.CompletedTask;
        }

        if (Enabled)
        {
            StartClient();
        }
        else
        {
            SetDisabled("disabled_by_user", "BACnet ist ausgesetzt (Wartung).");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _monitor.StateChanged -= OnMonitorStateChanged;

        return _clientStarted ? StopClientAsync() : Task.CompletedTask;
    }

    /// <summary>
    /// Setzt BACnet aus: Port zu, Polling aus, Werte <c>stale</c>.
    /// </summary>
    /// <param name="cancellationToken">Abbruchsignal.</param>
    /// <returns>Der Zustand nach der Aktion.</returns>
    public async Task<BacnetConnectionStatus> DisableAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            PersistEnabled(false);
            Enabled = false;

            await StopClientAsync().ConfigureAwait(false);

            // Einmal alle Werte als veraltet markieren - nicht pro Item.
            _cache.MarkAllStale();

            SetDisabled(
                "disabled_by_user",
                "BACnet wurde über die Oberfläche ausgesetzt - die Anlage wird nicht gelesen.");

            _errors.Report(
                "Bacnet",
                "bacnet_disabled",
                "BACnet wurde ausgesetzt (Wartung). Es werden keine Frames gesendet.",
                null,
                "warning");

            _logger.LogInformation(
                "BACnet wurde ausgesetzt: Port zu, Polling aus, {Values} Werte als veraltet markiert.",
                _cache.Snapshot().Length);

            return _monitor.Status;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Schaltet BACnet ein: sofort verbinden, ohne Backoff.
    /// </summary>
    /// <param name="cancellationToken">Abbruchsignal.</param>
    /// <returns>Der Zustand nach der Aktion.</returns>
    public async Task<BacnetConnectionStatus> EnableAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            PersistEnabled(true);
            Enabled = true;

            if (_options.Simulation)
            {
                if (!_clientStarted)
                {
                    _client.Start();
                    _clientStarted = true;
                }

                _monitor.ReportSuccess();
                _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);
                return _monitor.Status;
            }

            if (_clientStarted)
            {
                // Ein Neustart des Transports setzt den Backoff auf 0.
                _client.RequestReconnect();
            }
            else
            {
                StartClient();
            }

            // Sofort sichtbar: der Versuchszähler beginnt bei 0, der nächste
            // Versuch ist der Verbindungsaufbau (→ ADR-016, E2).
            _monitor.SetState(
                BacnetConnectionState.Connecting,
                errorCode: null,
                errorMessage: null,
                nextRetryAt: null,
                retryAttempt: 0);

            _logger.LogInformation("BACnet wurde eingeschaltet - die Verbindung wird sofort aufgebaut.");

            return _monitor.Status;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Baut den Port neu auf und setzt den Backoff zurück.
    /// </summary>
    /// <param name="cancellationToken">Abbruchsignal.</param>
    /// <returns>Der Zustand nach der Aktion.</returns>
    /// <remarks>
    /// Ist BACnet ausgesetzt, wird es zuerst eingeschaltet - ein Neustart, der
    /// nichts täte, wäre eine Falle.
    /// </remarks>
    public async Task<BacnetConnectionStatus> RestartAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return await EnableAsync(cancellationToken).ConfigureAwait(false);
        }

        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_options.Simulation)
            {
                _monitor.ReportSuccess();
                _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);
                return _monitor.Status;
            }

            if (_clientStarted)
            {
                _client.RequestReconnect();
            }
            else
            {
                StartClient();
            }

            _monitor.SetState(
                BacnetConnectionState.Connecting,
                errorCode: null,
                errorMessage: null,
                nextRetryAt: null,
                retryAttempt: 0);

            _logger.LogInformation("Ein BACnet-Neustart wurde ausgelöst: Port neu aufbauen, Backoff 0.");

            return _monitor.Status;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Baut die Verbindung neu auf - ohne den Zustand „ausgesetzt" zu ändern.
    /// </summary>
    /// <remarks>
    /// Ein Portwechsel aus der Oberfläche heraus soll sofort wirken. Ist
    /// BACnet ausgesetzt, wird **nichts** geöffnet: die Einstellung wird
    /// gespeichert und wirkt beim nächsten Einschalten.
    /// </remarks>
    public void RequestReconnect()
    {
        if (!Enabled || _options.Simulation)
        {
            return;
        }

        _client.RequestReconnect();
    }

    /// <summary>
    /// Wartet auf einen Zustandswechsel oder den Ablauf der Wartezeit.
    /// </summary>
    /// <param name="timeout">Die maximale Wartezeit.</param>
    /// <param name="cancellationToken">Abbruchsignal.</param>
    /// <returns>
    /// <c>true</c>, wenn ein Zustandswechsel signalisiert wurde (oder bereits
    /// anstand); <c>false</c>, wenn nur die Wartezeit abgelaufen ist.
    /// </returns>
    /// <remarks>
    /// Das Polling wartet **ereignisbasiert** statt in einer engen Schleife: ein
    /// Wechsel nach <c>Disabled</c> oder <c>Backoff</c> muss sofort wirken
    /// (→ ADR-016, E3).
    /// </remarks>
    public async Task<bool> WaitForChangeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await _changeSignal.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Nur die Wartezeit ist abgelaufen - kein Zustandswechsel.
            return false;
        }
    }

    /// <summary>
    /// Ist der Zustand für das Polling freigegeben?
    /// </summary>
    /// <remarks>
    /// Im Zustand <see cref="BacnetConnectionState.Degraded"/> läuft das Polling
    /// weiter - nur ein Erfolg führt zurück nach <c>Online</c>, und den liefert
    /// das Polling.
    /// </remarks>
    public bool CanPoll => IsPollable;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _monitor.StateChanged -= OnMonitorStateChanged;
        _lifecycle.Dispose();
        _changeSignal.Dispose();
    }

    /// <summary>
    /// Startet den Client und markiert ihn als laufend.
    /// </summary>
    private void StartClient()
    {
        try
        {
            _client.Start();
            _clientStarted = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _clientStarted = false;
            _monitor.SetError("start_failed", $"Der BACnet-Client konnte nicht gestartet werden: {ex.Message}");
            _health.Report(
                HealthComponentName,
                HealthState.Degraded,
                $"Der BACnet-Client konnte nicht gestartet werden: {ex.Message}");

            _logger.LogError(ex, "Der BACnet-Client konnte nicht gestartet werden.");
        }
    }

    /// <summary>
    /// Stoppt den Client und wartet auf das Ende des Transports.
    /// </summary>
    private async Task StopClientAsync()
    {
        if (!_clientStarted)
        {
            return;
        }

        _clientStarted = false;

        try
        {
            await _client.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Der BACnet-Client konnte nicht sauber beendet werden.");
        }
    }

    /// <summary>
    /// Setzt den Zustand auf „ausgesetzt" und meldet es.
    /// </summary>
    private void SetDisabled(string code, string message)
    {
        _monitor.SetState(BacnetConnectionState.Disabled, code, message, nextRetryAt: null, retryAttempt: 0);
    }

    /// <summary>
    /// Liest <c>Bacnet:Enabled</c> aus der Konfiguration.
    /// </summary>
    /// <remarks>
    /// Die Datei hat Vorrang vor den Options: der Wartungsschalter ist die
    /// ausdrückliche Wahl des Benutzers und darf nicht von einem
    /// Umgebungsvariablen-Default überschrieben werden.
    /// </remarks>
    private bool ReadEnabled()
    {
        var root = _config.Read();
        var section = Section(root);

        if (section is not null)
        {
            var node = section
                .FirstOrDefault(pair => string.Equals(pair.Key, EnabledKey, StringComparison.OrdinalIgnoreCase))
                .Value;

            if (node is JsonValue value && value.TryGetValue<bool>(out var enabled))
            {
                return enabled;
            }
        }

        return _options.Enabled;
    }

    /// <summary>
    /// Schreibt <c>Bacnet:Enabled</c> in die <c>config.json</c>.
    /// </summary>
    private void PersistEnabled(bool enabled)
    {
        try
        {
            _config.Mutate(config =>
            {
                var bacnet = ConfigStore.EnsureSection(config, BacnetOptions.SectionName);
                bacnet[EnabledKey] = enabled;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Der Laufzeitwert gilt trotzdem - nach einem Neustart wäre der
            // Schalter aber wieder auf dem alten Stand. Das muss sichtbar sein.
            _logger.LogError(
                ex,
                "Der Zustand Bacnet:Enabled={Enabled} konnte nicht gespeichert werden.",
                enabled);
        }
    }

    /// <summary>
    /// Ermittelt den Abschnitt in der Konfiguration (unabhängig von der
    /// Schreibweise).
    /// </summary>
    private static JsonObject? Section(JsonObject root)
        => root
            .FirstOrDefault(pair => string.Equals(pair.Key, BacnetOptions.SectionName, StringComparison.OrdinalIgnoreCase))
            .Value as JsonObject;

    /// <summary>
    /// Übersetzt einen Zustandswechsel in Health, Log und das Polling-Signal.
    /// </summary>
    private void OnMonitorStateChanged(object? sender, BacnetStateChangedEventArgs e)
    {
        _logger.LogInformation(
            "BACnet-Zustand: {Previous} -> {Current}{Message}",
            e.Previous,
            e.Current,
            string.IsNullOrWhiteSpace(e.Message) ? string.Empty : $" ({e.Message})");

        ReportHealth(e.Current);

        // Der Wechsel nach Backoff/Disabled macht alle Werte einmal stale.
        if (e.Current is BacnetConnectionState.Backoff
            or BacnetConnectionState.Faulted
            or BacnetConnectionState.Disabled)
        {
            _cache.MarkAllStale();
        }

        try
        {
            if (_changeSignal.CurrentCount == 0)
            {
                _changeSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Ein Signal steht bereits - das genügt.
        }

        StateChanged?.Invoke(this, e);
    }

    /// <summary>
    /// Meldet den Zustand an den Health-Reporter.
    /// </summary>
    /// <remarks>
    /// <c>degraded</c> - nicht <c>offline</c>: der Gateway lebt, nur die
    /// Anlage ist nicht erreichbar. <c>offline</c> bleibt dem
    /// Prozessausfall/LWT vorbehalten (→ ADR-016, E5).
    /// </remarks>
    private void ReportHealth(BacnetConnectionState state)
    {
        var status = _monitor.Status;

        switch (state)
        {
            case BacnetConnectionState.Online:
                _health.ReportHealthy(HealthComponentName, "Der BACnet-Bus ist erreichbar.");
                break;

            case BacnetConnectionState.Connecting:
                _health.Report(
                    HealthComponentName,
                    HealthState.Degraded,
                    "Die BACnet-Verbindung wird aufgebaut.");
                break;

            case BacnetConnectionState.Degraded:
                _health.Report(
                    HealthComponentName,
                    HealthState.Degraded,
                    status.LastErrorMessage ?? "Einzelne BACnet-Zugriffe schlagen fehl.");
                break;

            case BacnetConnectionState.Backoff:
            case BacnetConnectionState.Faulted:
                _health.Report(
                    HealthComponentName,
                    HealthState.Degraded,
                    DescribeRetry(status));
                break;

            case BacnetConnectionState.Disabled:
                _health.Report(
                    HealthComponentName,
                    HealthState.Degraded,
                    "BACnet ist ausgesetzt (Wartung).");
                break;
        }
    }

    /// <summary>
    /// Beschreibt den nächsten Verbindungsversuch.
    /// </summary>
    private string DescribeRetry(BacnetConnectionStatus status)
    {
        var reason = status.LastErrorMessage ?? "BACnet nicht erreichbar.";

        if (status.NextRetryAt is null)
        {
            return reason;
        }

        var seconds = Math.Max(0, (int)Math.Round((status.NextRetryAt.Value - _timeProvider.GetUtcNow()).TotalSeconds));

        return $"{reason} Reconnect in {seconds} s (Versuch {status.RetryAttempt}).".Trim();
    }
}
