using ComfoBox.Domain.Items;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Hardware;
using ComfoBox.Gateway.Health;
using Microsoft.Extensions.Options;

namespace ComfoBox.Gateway.Bacnet;

/// <summary>
/// Der Polling-Zyklus des Gateways.
/// </summary>
/// <remarks>
/// <para>
/// Die Prioritäten des Katalogs werden hier endlich ausgewertet (Befund A15):
/// </para>
/// <list type="bullet">
/// <item><c>Once</c> - einmal beim Start (Gerätetyp, Softwareversion, …)</item>
/// <item><c>Primary</c> - in jedem Zyklus</item>
/// <item><c>Secondary</c> - alle <c>SecondaryPollFactor</c> Zyklen</item>
/// <item><c>Slow</c> - stündlich, unabhängig vom Poll-Intervall</item>
/// </list>
/// <para>
/// Innerhalb eines Zyklus werden die primären Items zuerst gelesen - der
/// Nutzer sieht die wichtigsten Werte zuerst.
/// </para>
/// <para>
/// <b>Polling-Gate (ADR-016, E3):</b> Der Dienst startet den Client nicht
/// mehr selbst. Er wartet auf den <see cref="BacnetConnectionController"/>:
/// gepollt wird nur, wenn der Bus <c>Online</c> oder <c>Degraded</c> ist. Ein
/// laufender Zyklus bricht beim Zustandswechsel ab, und der Health-Status
/// kommt aus dem **Ergebnis** des Zyklus - nicht aus „Zyklus zu Ende".
/// </para>
/// </remarks>
public sealed class BacnetPollingService : BackgroundService
{
    /// <summary>
    /// Die Wartezeit, während der das Polling pausiert ist.
    /// </summary>
    /// <remarks>
    /// Kurz genug, damit eine Pause schnell wirkt - lang genug, damit der
    /// Gateway nicht in einer engen Schleife CPU verbraucht.
    /// </remarks>
    private static readonly TimeSpan PauseDelay = TimeSpan.FromSeconds(1);

    private readonly BacnetDevice _device;
    private readonly BacnetConnectionController _connection;
    private readonly IItemCatalog _catalog;
    private readonly HardwareAvailabilityGate _hardware;
    private readonly IHealthReporter _health;
    private readonly ILogger<BacnetPollingService> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly int _secondaryPollFactor;
    private readonly int _slowPollFactor;
    private int _paused;

    /// <summary>
    /// Erzeugt den Polling-Dienst.
    /// </summary>
    /// <param name="device">Das BACnet-Gerät.</param>
    /// <param name="connection">Der Verbindungszustand.</param>
    /// <param name="catalog">Der Item-Katalog.</param>
    /// <param name="hardware">Das Gate der Baugruppen-Verfügbarkeit.</param>
    /// <param name="gatewayOptions">Die Grundeinstellungen.</param>
    /// <param name="health">Der Health-Reporter.</param>
    /// <param name="logger">Logger.</param>
    public BacnetPollingService(
        BacnetDevice device,
        BacnetConnectionController connection,
        IItemCatalog catalog,
        HardwareAvailabilityGate hardware,
        IOptions<GatewayOptions> gatewayOptions,
        IHealthReporter health,
        ILogger<BacnetPollingService> logger)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(gatewayOptions);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(logger);

        _device = device;
        _connection = connection;
        _catalog = catalog;
        _hardware = hardware;
        _health = health;
        _logger = logger;

        _pollInterval = TimeSpan.FromSeconds(gatewayOptions.Value.PollIntervalSeconds);
        _secondaryPollFactor = gatewayOptions.Value.SecondaryPollFactor;
        // Priorität 3 soll stündlich gelesen werden - egal, wie kurz das
        // Poll-Intervall ist. Bei 60 s sind das 60 Zyklen, bei 30 s 120.
        _slowPollFactor = Math.Max(1, (int)Math.Round(3600.0 / gatewayOptions.Value.PollIntervalSeconds));
    }

    /// <summary>
    /// Ist das Polling pausiert?
    /// </summary>
    /// <remarks>
    /// Während einer Bus-Analyse wird nicht gepollt: die Abfragen des
    /// Gateways würden den Token belegen und den Umlauf stören.
    /// </remarks>
    public bool IsPaused => Volatile.Read(ref _paused) != 0;

    /// <summary>
    /// Pausiert das Polling oder lässt es wieder laufen.
    /// </summary>
    /// <param name="paused"><c>true</c> pausiert, <c>false</c> setzt fort.</param>
    public void SetPaused(bool paused) => Volatile.Write(ref _paused, paused ? 1 : 0);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var detectors = ItemsWith(static item => HardwareRequirements.IsDetector(item.Id));
        var once = ItemsWith(RefreshPriority.Once);
        var primary = ItemsWith(RefreshPriority.Primary);
        var secondary = ItemsWith(RefreshPriority.Secondary);
        var slow = ItemsWith(RefreshPriority.Slow);
        var withoutPriority = ItemsWith(RefreshPriority.None);

        _logger.LogInformation(
            "Polling startet: {Once} einmalige, {Primary} primäre, {Secondary} sekundäre, {Slow} langsame "
            + "(alle {SlowFactor} Zyklen), {Other} Items ohne Priorität, {Detectors} Typ-Parameter.",
            once.Count,
            primary.Count,
            secondary.Count,
            slow.Count,
            _slowPollFactor,
            withoutPriority.Count,
            detectors.Count);

        LogSharedBacnetObjects();

        var cycle = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            // Auf den Verbindungszustand **warten** statt ihn zu pollen: ein
            // Wechsel nach Disabled/Backoff wirkt sofort (ADR-016, E3).
            if (!_connection.CanPoll)
            {
                await _connection.WaitForChangeAsync(_pollInterval, stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (IsPaused)
            {
                // Während der Bus-Analyse wird nicht gepollt. Der Token
                // soll ungestört am Ring entlanglaufen.
                await Task.Delay(PauseDelay, stoppingToken).ConfigureAwait(false);
                continue;
            }

            var read = 0;
            var attempted = 0;

            try
            {
                var items = new List<ItemDefinition>();

                if (cycle == 0)
                {
                    items.AddRange(once);

                    // Die Typ-Parameter entscheiden, ob die zugehörigen Items
                    // überhaupt existieren - sie werden deshalb **vor** dem
                    // ersten regulären Zyklus gelesen.
                    items.AddRange(detectors);
                }
                else if (cycle % _slowPollFactor == 0)
                {
                    items.AddRange(detectors);
                }

                items.AddRange(
                    PollPlan.ForCycle(
                        primary,
                        secondary,
                        withoutPriority,
                        slow,
                        cycle,
                        _secondaryPollFactor,
                        _slowPollFactor)
                        // Die Typ-Parameter haben ihren eigenen Durchlauf oben.
                        .Where(static item => !HardwareRequirements.IsDetector(item.Id))
                        .Where(_hardware.ShouldPoll));

                attempted = items.Count;
                read = (await _device.ReadItemsAsync(items, stoppingToken).ConfigureAwait(false)).Count;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Der Legacy hat hier den ganzen Gateway zerstört (Befund A7).
                _logger.LogError(ex, "Der Poll-Zyklus ist fehlgeschlagen - der Gateway läuft weiter.");
                _health.Report("Bacnet", HealthState.Degraded, $"Der Poll-Zyklus ist fehlgeschlagen: {ex.Message}");
            }

            // Health aus dem **Ergebnis** - nicht aus „Zyklus zu Ende"
            // (Befund B5). Ein Wechsel des Zustands während des Zyklus
            // überlässt die Meldung dem Controller.
            ReportCycleHealth(read, attempted);

            cycle++;

            // Wartezeit **oder** Zustandswechsel - ein Wechsel bricht die
            // Wartezeit sofort ab.
            await _connection.WaitForChangeAsync(_pollInterval, stoppingToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Polling beendet.");
    }

    /// <summary>
    /// Meldet den Health-Zustand aus dem Ergebnis eines Zyklus.
    /// </summary>
    /// <param name="read">Die Anzahl der erfolgreich gelesenen Items.</param>
    /// <param name="attempted">Die Anzahl der versuchten Items.</param>
    private void ReportCycleHealth(int read, int attempted)
    {
        if (!_connection.CanPoll)
        {
            // Der Zustand hat sich während des Zyklus geändert - die Meldung
            // gehört dem Controller.
            return;
        }

        if (attempted == 0)
        {
            _health.ReportHealthy("Bacnet", "Der BACnet-Bus ist erreichbar.");
            return;
        }

        if (read == 0)
        {
            _health.Report(
                "Bacnet",
                HealthState.Degraded,
                $"Kein Wert von {attempted} Items lesbar - die ComfoBox antwortet nicht.");

            return;
        }

        if (read < attempted)
        {
            _health.Report(
                "Bacnet",
                HealthState.Degraded,
                $"{attempted - read} von {attempted} Items nicht lesbar.");

            return;
        }

        _health.ReportHealthy("Bacnet", "Der BACnet-Bus ist erreichbar.");
    }

    /// <summary>
    /// Liefert alle Items einer Priorität in Katalog-Reihenfolge.
    /// </summary>
    private List<ItemDefinition> ItemsWith(RefreshPriority priority)
        => ItemsWith(item => item.Priority == priority);

    /// <summary>
    /// Liefert alle Items, die die Bedingung erfüllen (Katalog-Reihenfolge).
    /// </summary>
    private List<ItemDefinition> ItemsWith(Func<ItemDefinition, bool> predicate)
        => [.. _catalog.All.Where(predicate)];

    /// <summary>
    /// Meldet BACnet-Objekte, die von **mehreren** Items gelesen werden.
    /// </summary>
    /// <remarks>
    /// Im Katalog gibt es drei solche Doppelbelegungen - sie sind **beabsichtigt**:
    /// die Ausgänge <c>R4</c>, <c>Y1</c> und <c>Y2</c> stehen einmal als
    /// Test-Topic (<c>Tests/*</c>, Inbetriebnahme) und einmal als Zustands-Topic
    /// (<c>States/Outputs/*</c>, Istwert). Beide Topics zeigen denselben Rohwert;
    /// ein Hinweis beim Start erspart die Suche, warum Home Assistant einen Wert
    /// „außerhalb des Bereichs" meldet.
    /// </remarks>
    private void LogSharedBacnetObjects()
    {
        var shared = _catalog.All
            .GroupBy(item => item.BacnetObjectId)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key);

        foreach (var group in shared)
        {
            _logger.LogInformation(
                "BACnet-Objekt {ObjectId} wird von {Count} Items gelesen: {Items}. "
                + "Das ist im Katalog beabsichtigt (Test- und Zustands-Topic).",
                group.Key,
                group.Count(),
                string.Join(", ", group.Select(item => item.TopicPath)));
        }
    }
}
