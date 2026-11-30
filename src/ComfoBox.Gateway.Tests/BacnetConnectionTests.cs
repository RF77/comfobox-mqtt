using ComfoBox.Bacnet;
using ComfoBox.Bacnet.Serialize;
using ComfoBox.Domain.Items;
using ComfoBox.Domain.Values;
using ComfoBox.Gateway.Bacnet;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Hardware;
using ComfoBox.Gateway.Health;
using ComfoBox.Gateway.Mqtt;
using ComfoBox.Gateway.Protection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ComfoBox.Gateway.Tests;

/// <summary>
/// Tests für den BACnet-Verbindungszustand, das Polling-Gate und den
/// Schreibschutz (→ ADR-016, P0/P1).
/// </summary>
public sealed class BacnetConnectionTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "comfobox-connection-" + Guid.NewGuid().ToString("N"));

    private readonly ScriptedBacnetClient _client = new();
    private readonly ValueCache _cache = new();
    private readonly ErrorCollector _errors = new();
    private readonly HealthReporter _health = new();
    private readonly BacnetConnectionMonitor _monitor = new();
    private readonly WriteCounter _counter;

    private readonly TestCatalog _catalog = new(
        Item(61, RefreshPriority.Primary),
        Item(62, RefreshPriority.Primary),
        Item(63, RefreshPriority.Secondary));

    /// <summary>
    /// Erzeugt die Testumgebung.
    /// </summary>
    public BacnetConnectionTests()
    {
        Directory.CreateDirectory(_directory);
        _counter = new WriteCounter(Path.Combine(_directory, WriteCounter.FileName));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // Der Schreibzähler kann noch gesperrt sein - das stört nicht.
            }
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Aussetzen persistiert <c>Bacnet:Enabled=false</c> und überlebt einen Neustart.
    /// </summary>
    [Fact]
    public async Task Disable_PersistsInConfig()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        _cache.Update("item.61", new AnalogValue(21.5f, null, null, null));
        Assert.False(_cache.IsMarkedStale("item.61"));

        await controller.DisableAsync(CancellationToken.None);

        Assert.False(controller.Enabled);
        Assert.Equal(BacnetConnectionState.Disabled, controller.Status.State);
        Assert.Equal("disabled_by_user", controller.Status.LastError);

        // Die Werte sind einmal als veraltet markiert - sie sehen nicht mehr
        // wie frische Werte aus.
        Assert.True(_cache.IsMarkedStale("item.61"));

        // Die Datei ist die Wahrheit - ein Neustart liest sie.
        var persisted = new ConfigStore(_directory).Read();
        Assert.False(persisted["Bacnet"]!["Enabled"]!.GetValue<bool>());

        // Neuer Controller, gleiche Datei, Options sagen weiterhin "an".
        var restarted = CreateController(enabled: true);
        await restarted.StartAsync(CancellationToken.None);

        Assert.False(restarted.Enabled);
        Assert.Equal(BacnetConnectionState.Disabled, restarted.Status.State);
    }

    /// <summary>
    /// Einschalten setzt den Versuchszähler zurück und verbindet sofort.
    /// </summary>
    [Fact]
    public async Task Enable_ResetsBackoff()
    {
        var controller = CreateController(enabled: false);
        await controller.StartAsync(CancellationToken.None);

        Assert.Equal(BacnetConnectionState.Disabled, controller.Status.State);

        // Ein Zustand mitten im Backoff.
        _monitor.SetState(
            BacnetConnectionState.Backoff,
            "timeout",
            "Keine Antwort.",
            DateTimeOffset.UtcNow.AddSeconds(40),
            retryAttempt: 4);

        await controller.EnableAsync(CancellationToken.None);

        Assert.True(controller.Enabled);
        Assert.Equal(0, controller.Status.RetryAttempt);
        Assert.Null(controller.Status.NextRetryAt);
        Assert.NotEqual(BacnetConnectionState.Disabled, controller.Status.State);

        // Ein weiteres Einschalten baut die Verbindung neu auf.
        await controller.EnableAsync(CancellationToken.None);
        Assert.Equal(1, _client.Reconnects);
    }

    /// <summary>
    /// Ein Neustart bei ausgesetztem BACnet schaltet zuerst ein.
    /// </summary>
    [Fact]
    public async Task Restart_WhenDisabled_EnablesAndRebuilds()
    {
        var controller = CreateController(enabled: false);
        await controller.StartAsync(CancellationToken.None);

        await controller.RestartAsync(CancellationToken.None);

        Assert.True(controller.Enabled);
        Assert.NotEqual(BacnetConnectionState.Disabled, controller.Status.State);
    }

    /// <summary>
    /// Bei ausgesetztem BACnet wird ein Schreibvorgang abgelehnt - ohne den
    /// Schreibzähler zu verbrauchen.
    /// </summary>
    [Fact]
    public async Task Write_WhenDisabled_ReturnsConflict_AndDoesNotCount()
    {
        var controller = CreateController(enabled: false);
        await controller.StartAsync(CancellationToken.None);

        var device = CreateDevice(controller);

        var outcome = await device.WriteAsync(Item(62), 21.5, CancellationToken.None);

        Assert.Equal(WriteOutcome.BacnetDisabled, outcome);
        Assert.Equal(0, _counter.Count);
        Assert.Empty(_client.WrittenObjects);
    }

    /// <summary>
    /// Im Backoff wird ebenfalls abgelehnt - ohne Zählerverbrauch.
    /// </summary>
    [Fact]
    public async Task Write_WhenBackoff_ReturnsNotOnline_AndDoesNotCount()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        _monitor.SetState(
            BacnetConnectionState.Backoff,
            "timeout",
            "Keine Antwort.",
            DateTimeOffset.UtcNow.AddSeconds(40),
            retryAttempt: 2);

        var device = CreateDevice(controller);

        var outcome = await device.WriteAsync(Item(62), 21.5, CancellationToken.None);

        Assert.Equal(WriteOutcome.BacnetNotOnline, outcome);
        Assert.Equal(0, _counter.Count);
        Assert.Empty(_client.WrittenObjects);
    }

    /// <summary>
    /// Ein laufender Zyklus bricht ab, sobald der Zustand den Bus verlässt.
    /// </summary>
    [Fact]
    public async Task Polling_AbortsCycle_WhenStateLeavesOnline()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

        // Nach dem ersten Item fällt der Bus in den Backoff.
        _client.OnRead = _ => _monitor.SetState(
            BacnetConnectionState.Backoff,
            "timeout",
            "Keine Antwort.",
            DateTimeOffset.UtcNow.AddSeconds(40),
            retryAttempt: 1);

        var device = CreateDevice(controller);
        var items = new List<ItemDefinition> { Item(61), Item(62), Item(63) };

        var read = await device.ReadItemsAsync(items, CancellationToken.None);

        Assert.Single(read);
        Assert.Single(_client.ReadObjects);
    }

    /// <summary>
    /// Bei ausgesetztem BACnet läuft kein Poll-Zyklus.
    /// </summary>
    [Fact]
    public async Task Polling_DoesNotRun_WhenDisabled()
    {
        var controller = CreateController(enabled: false);
        await controller.StartAsync(CancellationToken.None);

        var service = CreatePolling(controller);
        await service.StartAsync(CancellationToken.None);

        try
        {
            await Task.Delay(250, CancellationToken.None);

            Assert.Empty(_client.ReadObjects);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Sobald der Bus online ist, pollt der Dienst.
    /// </summary>
    [Fact]
    public async Task Polling_Runs_WhenOnline()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        var service = CreatePolling(controller);
        await service.StartAsync(CancellationToken.None);

        try
        {
            _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

            await WaitUntilAsync(
                () => _client.ReadObjects.Count > 0,
                "Im Zustand Online muss das Polling laufen.");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Health wird aus dem Ergebnis gemeldet - nicht aus „Zyklus zu Ende".
    /// </summary>
    [Fact]
    public async Task Health_IsDegraded_WhenNoReadSucceeds()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        _client.FailReads = true;

        var service = CreatePolling(controller);
        await service.StartAsync(CancellationToken.None);

        try
        {
            _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

            await WaitUntilAsync(
                () => HealthOf("Bacnet") == HealthState.Degraded,
                "Ohne einen einzigen lesbaren Wert muss der Health-Status degraded sein.");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Nach dem ersten Erfolg erholt sich der Health-Status.
    /// </summary>
    [Fact]
    public async Task Health_Recovers_AfterFirstSuccess()
    {
        var controller = CreateController(enabled: true);
        await controller.StartAsync(CancellationToken.None);

        _client.FailReads = true;

        var service = CreatePolling(controller);
        await service.StartAsync(CancellationToken.None);

        try
        {
            _monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

            await WaitUntilAsync(
                () => HealthOf("Bacnet") == HealthState.Degraded,
                "Zuerst muss der Zustand degraded sein.");

            _client.FailReads = false;

            await WaitUntilAsync(
                () => HealthOf("Bacnet") == HealthState.Online,
                "Nach einem erfolgreichen Zyklus muss der Zustand wieder online sein.");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Die MSTP-Adresse darf nicht der ComfoBox-MAC entsprechen.
    /// </summary>
    [Fact]
    public void AddressValidation_RejectsSameStationAndDeviceId()
    {
        var valid = new BacnetOptions { ThisStation = 4, DeviceId = 1, MaxMaster = 127 };
        Assert.True(BacnetOptions.TryValidateStations(valid, out var error));
        Assert.Null(error);

        var same = new BacnetOptions { ThisStation = 1, DeviceId = 1, MaxMaster = 127 };

        Assert.False(BacnetOptions.TryValidateStations(same, out var message));
        Assert.Contains("ThisStation", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// MaxMaster muss die eigenen Adressen abdecken.
    /// </summary>
    [Fact]
    public void MaxMasterValidation_RejectsTooSmall()
    {
        var tooSmall = new BacnetOptions { ThisStation = 4, DeviceId = 1, MaxMaster = 3 };

        Assert.False(BacnetOptions.TryValidateStations(tooSmall, out var message));
        Assert.Contains("MaxMaster", message, StringComparison.Ordinal);

        // MaxMaster muss auch die Geräte-ID abdecken.
        var belowDevice = new BacnetOptions { ThisStation = 1, DeviceId = 5, MaxMaster = 3 };

        Assert.False(BacnetOptions.TryValidateStations(belowDevice, out _));
    }

    /// <summary>
    /// Erzeugt den Controller mit den Test-Attrappen.
    /// </summary>
    private BacnetConnectionController CreateController(bool enabled)
    {
        var options = Options.Create(new BacnetOptions
        {
            Port = "COM_TEST",
            Baudrate = 38400,
            DeviceId = 1,
            ThisStation = 3,
            Enabled = enabled,
        });

        return new BacnetConnectionController(
            _client,
            _monitor,
            new ConfigStore(_directory),
            _health,
            _cache,
            _errors,
            options,
            TimeProvider.System,
            NullLogger<BacnetConnectionController>.Instance);
    }

    /// <summary>
    /// Erzeugt das BACnet-Gerät mit dem Verbindungs-Gate.
    /// </summary>
    private BacnetDevice CreateDevice(BacnetConnectionController controller)
    {
        var bacnet = Options.Create(new BacnetOptions
        {
            Port = "COM_TEST",
            Baudrate = 38400,
            DeviceId = 1,
            ItemTimeoutMs = 500,
        });

        var gateway = Options.Create(new GatewayOptions { BaseTopic = "ComfoBox" });

        return new BacnetDevice(
            _client,
            _cache,
            _errors,
            _counter,
            bacnet,
            gateway,
            new BacnetRuntimeSettings(bacnet.Value.DeviceId, bacnet.Value.ItemTimeoutMs),
            new GatewayRuntimeSettings(expertMode: false),
            NullLogger<BacnetDevice>.Instance,
            hardware: null,
            connection: controller);
    }

    /// <summary>
    /// Erzeugt den Polling-Dienst.
    /// </summary>
    private BacnetPollingService CreatePolling(BacnetConnectionController controller)
    {
        var gateway = Options.Create(new GatewayOptions
        {
            BaseTopic = "ComfoBox",
            PollIntervalSeconds = 1,
            SecondaryPollFactor = 1,
        });

        var mqtt = Options.Create(new MqttOptions
        {
            Brokers = [new MqttBrokerOptions { Host = "localhost", Port = 1883 }],
        });

        var hardware = new HardwareAvailabilityGate(
            _cache,
            _catalog,
            new MqttTopicMap(_catalog, "ComfoBox", expertModeEnabled: false),
            new RecordingMqttPublisher(),
            _errors,
            mqtt.Value,
            NullLogger<HardwareAvailabilityGate>.Instance);

        return new BacnetPollingService(
            CreateDevice(controller),
            controller,
            _catalog,
            hardware,
            gateway,
            _health,
            NullLogger<BacnetPollingService>.Instance);
    }

    /// <summary>
    /// Wartet, bis die Bedingung erfüllt ist (mit Zeitlimit).
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string message, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail(message);
    }

    /// <summary>
    /// Der Health-Zustand einer Komponente (oder <c>null</c>).
    /// </summary>
    private HealthState? HealthOf(string component)
        => _health.Components.TryGetValue(component, out var state) ? state.State : null;

    /// <summary>
    /// Erzeugt ein Item.
    /// </summary>
    private static ItemDefinition Item(
        uint objectId,
        RefreshPriority priority = RefreshPriority.None,
        bool readOnly = false)
        => new()
        {
            Id = $"item.{objectId}",
            Group = "Zone",
            Name = objectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            BacnetObjectId = (int)objectId,
            Kind = ItemValueKind.Analog,
            Priority = priority,
            IsReadOnly = readOnly,
        };

    /// <summary>
    /// Ein Katalog aus wenigen Items - der echte Katalog hat 127.
    /// </summary>
    private sealed class TestCatalog : IItemCatalog
    {
        private readonly List<ItemDefinition> _items;

        public TestCatalog(params ItemDefinition[] items) => _items = [.. items];

        public IReadOnlyList<ItemDefinition> All => _items;

        public ItemDefinition? Find(string id)
            => _items.FirstOrDefault(item => item.Id == id);

        public ItemDefinition? FindByTopicPath(string topicPath)
            => _items.FirstOrDefault(item => item.TopicPath == topicPath);

        public IReadOnlyList<ItemDefinition> ByGroup(string group)
            => [.. _items.Where(item => item.Group == group)];
    }

    /// <summary>
    /// Ein BACnet-Client, der Erfolg und Fehler gezielt zulässt.
    /// </summary>
    private sealed class ScriptedBacnetClient : IBacnetClient
    {
        public List<uint> ReadObjects { get; } = [];

        public List<uint> WrittenObjects { get; } = [];

        public bool FailReads { get; set; }

        public int Reconnects { get; private set; }

        public Action<uint>? OnRead { get; set; }

        public int Timeout { get; set; } = 500;

        public int Retries { get; set; } = 1;

        public int TransmitTimeout { get; set; } = 1000;

        public uint WritePriority { get; set; }

        public event EventHandler<BacnetIamEventArgs>? IamReceived
        {
            add => _ = value;
            remove => _ = value;
        }

        public void Start()
        {
        }

        public Task StopAsync() => Task.CompletedTask;

        public void RequestReconnect() => Reconnects++;

        public Task WhoIsAsync(int lowLimit = -1, int highLimit = -1, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> ProbeAsync(
            BacnetAddress address,
            BacnetObjectId objectId,
            int timeoutMs,
            CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<IList<BacnetValue>> ReadPropertyAsync(
            BacnetAddress address,
            BacnetObjectId objectId,
            BacnetPropertyIds propertyId,
            uint arrayIndex = ASN1.BACNET_ARRAY_ALL,
            CancellationToken cancellationToken = default)
        {
            ReadObjects.Add(objectId.Instance);
            OnRead?.Invoke(objectId.Instance);

            if (FailReads)
            {
                throw new BacnetTimeoutException($"Objekt {objectId.Instance} antwortet nicht.");
            }

            return Task.FromResult<IList<BacnetValue>>([new BacnetValue(21.5f)]);
        }

        public Task WritePropertyAsync(
            BacnetAddress address,
            BacnetObjectId objectId,
            BacnetPropertyIds propertyId,
            IEnumerable<BacnetValue> values,
            CancellationToken cancellationToken = default)
        {
            WrittenObjects.Add(objectId.Instance);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
