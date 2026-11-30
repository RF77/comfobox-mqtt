using ComfoBox.Bacnet;
using ComfoBox.Bacnet.Serial;
using ComfoBox.Bacnet.Serialize;
using ComfoBox.Domain.Items;
using ComfoBox.Gateway.Bacnet;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Derived;
using ComfoBox.Gateway.Hardware;
using ComfoBox.Gateway.Health;
using ComfoBox.Gateway.Logging;
using ComfoBox.Gateway.Mqtt;
using ComfoBox.Gateway.Protection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace ComfoBox.Gateway;

/// <summary>
/// Die Registrierung der Dienste des Gateways.
/// </summary>
/// <remarks>
/// Die Registrierung steht bewusst **nicht** in <c>Program.cs</c>, sondern
/// hier: so kann ein Test den kompletten DI-Container aufbauen und prüfen,
/// dass der Gateway tatsächlich startet.
/// </remarks>
public static class GatewayServiceCollectionExtensions
{
    /// <summary>
    /// Registriert alle Dienste des Gateways.
    /// </summary>
    /// <param name="services">Der Service-Container.</param>
    /// <param name="configuration">Die Konfiguration.</param>
    /// <param name="contentRootPath">Der Arbeitsverzeichnis-Pfad (für das Datenverzeichnis).</param>
    /// <param name="logBuffer">Der In-Memory-Logpuffer.</param>
    /// <param name="startBackgroundServices">
    /// Sollen die Hintergrunddienste (BACnet-Polling, MQTT-Verbindung) laufen?
    /// Ein Test schaltet sie ab - er darf weder den seriellen Port öffnen
    /// noch sich mit einem Broker verbinden.
    /// </param>
    /// <returns>Der Service-Container.</returns>
    public static IServiceCollection AddGatewayServices(
        this IServiceCollection services,
        IConfiguration configuration,
        string contentRootPath,
        InMemoryLogSink logBuffer,
        bool startBackgroundServices = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logBuffer);

        // -------------------------------------------------------------------
        // Konfiguration: binden, validieren, bei Start durchsetzen.
        // -------------------------------------------------------------------
        services.AddOptions<GatewayOptions>()
            .Bind(configuration.GetSection(GatewayOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => o.BaseTopic == "ComfoBox" || !o.BaseTopic.Contains('/'), "Gateway:BaseTopic darf kein '/' enthalten.")
            .ValidateOnStart();

        services.AddOptions<BacnetOptions>()
            .Bind(configuration.GetSection(BacnetOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                o => BacnetOptions.IsAllowedBaudrate(o.Baudrate),
                $"Bacnet:Baudrate muss einer der folgenden Werte sein: {string.Join(", ", BacnetOptions.AllowedBaudrates)}.")
            .Validate(
                o => BacnetOptions.TryValidateStations(o, out _),
                "Bacnet:ThisStation und Bacnet:MaxMaster sind unplausibel. ThisStation darf nicht gleich DeviceId "
                + "sein, und MaxMaster muss mindestens ThisStation und DeviceId abdecken.")
            .ValidateOnStart();

        services.AddOptions<MqttOptions>()
            .Bind(configuration.GetSection(MqttOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                o => MqttOptions.IsConfigurationValid(o),
                "Mqtt:Brokers muss mindestens einen Broker mit Host und Port enthalten, "
                + "solange Mqtt:Enabled true ist.")
            .ValidateOnStart();

        services.AddOptions<LoggingOptions>()
            .Bind(configuration.GetSection(LoggingOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                o => LoggingOptions.IsValidLevel(o.Level),
                $"Logging:Level muss einer der folgenden Werte sein: {string.Join(", ", LoggingOptions.AllowedLevels)}.")
            .ValidateOnStart();

        // Die Options-Klassen selbst als Singleton - mehrere Dienste brauchen sie
        // direkt (nicht nur über IOptions<T>).
        //
        // Wichtig: jeder Typ, der als Parameter eines Minimal-API-Endpunkts
        // auftaucht, muss hier registriert sein. Sonst hält die
        // RequestDelegateFactory den Parameter für einen Request-Body - und
        // ein GET mit Body-Parameter ist ein Fehler ("Body was inferred but
        // the method does not allow inferred body parameters").
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<GatewayOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<BacnetOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MqttOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<LoggingOptions>>().Value);

        // -------------------------------------------------------------------
        // Kern
        // -------------------------------------------------------------------
        var dataDirectory = ResolveDataDirectory(contentRootPath, configuration);

        services.AddSingleton<IItemCatalog>(_ => new ItemCatalog());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(logBuffer);
        services.AddSingleton<IErrorCollector>(sp => new ErrorCollector(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHealthReporter, HealthReporter>();

        // Die zur Laufzeit geltenden Parameter der seriellen Schnittstelle.
        // Sie starten mit den Werten aus der Konfiguration und werden bei
        // einem Portwechsel aus der Oberfläche heraus aktualisiert.
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<BacnetOptions>>().Value;

            return new SerialPortSettings(options.Port, options.Baudrate);
        });

        // Geräte-ID und Zeitfenster je Item - ebenfalls zur Laufzeit änderbar.
        // Der BacnetDevice liest sie bei jedem Zugriff, damit eine korrigierte
        // Geräte-ID sofort wirkt und kein Neustart nötig ist.
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<BacnetOptions>>().Value;

            return new BacnetRuntimeSettings(options.DeviceId, options.ItemTimeoutMs);
        });

        // Der Experten-Modus: er entscheidet bei jedem Schreibvorgang, ob ein
        // sensibles Item geschrieben werden darf. Deshalb Laufzeit-Wert und
        // nicht der beim Start gebundene Options-Wert - sonst wirkt das
        // Umschalten in der Oberfläche erst nach einem Neustart.
        services.AddSingleton(sp =>
            new GatewayRuntimeSettings(sp.GetRequiredService<IOptions<GatewayOptions>>().Value.ExpertMode));
        services.AddSingleton<IValueCache>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;

            // Ein Wert gilt erst als veraltet, wenn er drei Poll-Zyklen alt ist -
            // sekundäre Items werden nur alle SecondaryPollFactor Zyklen gelesen.
            var staleAfter = TimeSpan.FromSeconds(
                options.PollIntervalSeconds * options.SecondaryPollFactor * 3);

            return new ValueCache(sp.GetRequiredService<TimeProvider>(), staleAfter);
        });
        services.AddSingleton<IWriteCounter>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
            var path = Path.Combine(dataDirectory, WriteCounter.FileName);

            return new WriteCounter(path, options.MaxWritesPer24h, sp.GetRequiredService<TimeProvider>());
        });

        // Der Verbindungszustand des BACnet-Busses (→ ADR-016, E1). Er wird
        // sowohl vom Transport als auch vom Gateway-Controller benutzt - es
        // gibt bewusst nur **einen** Zustand.
        services.AddSingleton(sp => new BacnetConnectionMonitor(sp.GetRequiredService<TimeProvider>()));

        // Die persistente Konfiguration (Bacnet:Enabled). Sie wird auch von
        // der API gebraucht - deshalb TryAddSingleton: es darf nur **eine**
        // Instanz geben, sonst sieht der eine Teil die Schreibvorgänge des
        // anderen nicht (der Store hält einen In-Memory-Cache).
        services.TryAddSingleton(sp => new ConfigStore(
            dataDirectory,
            sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton<IBacnetClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<BacnetOptions>>().Value;
            var settings = sp.GetRequiredService<SerialPortSettings>();

            // Simulationsbetrieb: kein serieller Port, keine ComfoBox.
            // Die Werte kommen aus dem Katalog (deterministisch) oder aus
            // einer Wert-Datei. Siehe ADR-013.
            if (options.Simulation)
            {
                return new SimulatedBacnetClient(
                    sp.GetRequiredService<IItemCatalog>(),
                    sp.GetRequiredService<ILogger<SimulatedBacnetClient>>(),
                    options.SimulationValuesPath);
            }

            var serial = new BacnetSerialOptions
            {
                PortName = options.Port,
                BaudRate = options.Baudrate,
                ReadTimeoutMs = options.ItemTimeoutMs,
                WriteTimeoutMs = options.ItemTimeoutMs,
            };

            // Die Fabrik liest ihre Parameter **bei jedem Öffnen** aus den
            // SerialPortSettings - so kann der Port zur Laufzeit gewechselt
            // werden, ohne dass der Gateway neu startet.
            //
            // Der Ringpuffer der Bus-Ereignisse wird als Beobachter
            // übergeben: er schreibt im Hot-Path **nur** in vorbelegte
            // Arrays - ohne Log, ohne I/O, ohne Sperre.
            var transport = new BacnetMstpTransport(
                new GatewaySerialPortFactory(settings, options.ItemTimeoutMs),
                new BacnetMstpOptions
                {
                    ThisStation = (short)options.ThisStation,
                    MaxMaster = (byte)options.MaxMaster,
                    ReconnectDelay = TimeSpan.FromSeconds(options.Reconnect.InitialDelaySeconds),
                    MaxReconnectDelay = TimeSpan.FromSeconds(options.Reconnect.MaxDelaySeconds),
                    ReconnectJitterPercent = options.Reconnect.JitterPercent,
                    StableOnlineResetAfter = TimeSpan.FromSeconds(options.Reconnect.ResetAfterSeconds),
                    ProbeTimeout = TimeSpan.FromSeconds(options.ProbeTimeoutSeconds),
                    BusSilenceTimeout = TimeSpan.FromSeconds(options.BusSilenceTimeoutSeconds),
                    Serial = serial,
                },
                sp.GetRequiredService<ILogger<BacnetMstpTransport>>(),
                sp.GetRequiredService<MstpEventRecorder>(),
                sp.GetRequiredService<BacnetConnectionMonitor>());

            var client = new BacnetClient(transport, sp.GetRequiredService<ILogger<BacnetClient>>())
            {
                Timeout = options.ItemTimeoutMs,
                Retries = options.Retries,
                WritePriority = (uint)options.WritePriority,
            };

            // Die Probe ist der einzige Beweis, dass der Bus antwortet: ein
            // WhoIs plus eine bestätigte ReadProperty auf ein bekanntes Item
            // (→ ADR-016, E3). Ohne sie würde der Gateway nach dem Öffnen
            // blind senden.
            var runtime = sp.GetRequiredService<BacnetRuntimeSettings>();
            var catalog = sp.GetRequiredService<IItemCatalog>().All;
            var probeItem = catalog.FirstOrDefault(static item => item.Priority == RefreshPriority.Once)
                ?? (catalog.Count > 0 ? catalog[0] : null);

            if (probeItem is not null)
            {
                var probeObject = new BacnetObjectId(
                    BacnetObjectTypes.OBJECT_ANALOG_VALUE,
                    (uint)probeItem.BacnetObjectId);

                transport.Probe = cancellationToken => client.ProbeAsync(
                    runtime.DeviceAddress,
                    probeObject,
                    options.ProbeTimeoutSeconds * 1000,
                    cancellationToken);
            }

            return client;
        });

        // Der Verbindungs-Controller: Zustand, Enabled-Persistenz, Health und
        // das Aussetzen/Einschalten (→ ADR-016, E4).
        services.AddSingleton<BacnetConnectionController>();
        services.AddSingleton<BacnetDevice>();

        // Der Ringpuffer der MS/TP-Ereignisse. Er wird vom Zustandsautomaten
        // allokationsfrei gefüllt und von der Bus-Analyse ausgewertet.
        services.AddSingleton<MstpEventRecorder>();

        // Die Bus-Analyse: sie liest den Token-Umlauf mit, ohne die ComfoBox
        // zu verändern. Das Logging passiert in ihr - **nicht** im Hot-Path
        // des Zustandsautomaten.
        services.AddSingleton<BacnetBusAnalyzer>();

        // Das Polling wird als Singleton registriert, damit die Bus-Analyse
        // es für die Dauer einer Beobachtung pausieren kann.
        services.AddSingleton<BacnetPollingService>();

        if (startBackgroundServices)
        {
            // Der Controller startet **vor** dem Polling: er öffnet den Port
            // und führt die Probe aus. Das Polling wartet auf „Online".
            services.AddHostedService(sp => sp.GetRequiredService<BacnetConnectionController>());
            services.AddHostedService(sp => sp.GetRequiredService<BacnetPollingService>());
            services.AddHostedService(sp => sp.GetRequiredService<BacnetBusAnalyzer>());
        }

        // -------------------------------------------------------------------
        // MQTT (Phase 3): Verbindungen, Publisher, Subscriber, Discovery, Status.
        //
        // MQTT lässt sich vollständig abschalten (Mqtt:Enabled=false) - der
        // übliche Betrieb mit der Home-Assistant-Integration über REST/SSE
        // braucht keinen Broker. Dann starten **keine** MQTT-Hintergrunddienste:
        // kein Verbindungsversuch, keine Discovery, keine Werte-Publishes und
        // keine Schreib-Topics. Die Dienste bleiben registriert, damit der
        // Reconnect-Endpunkt weiterhin eine klare Antwort geben kann.
        // -------------------------------------------------------------------
        var mqttEnabled = configuration
            .GetSection(MqttOptions.SectionName)
            .GetValue("Enabled", true);

        services.AddSingleton(sp =>
        {
            var gateway = sp.GetRequiredService<IOptions<GatewayOptions>>().Value;
            var runtime = sp.GetRequiredService<GatewayRuntimeSettings>();

            return new MqttTopicMap(
                sp.GetRequiredService<IItemCatalog>(),
                gateway.BaseTopic,
                runtime.ExpertMode);
        });

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MqttOptions>>().Value;

            return new MqttConnectionFactory(options, sp.GetRequiredService<MqttTopicMap>());
        });

        services.AddSingleton<MqttClientRegistry>();
        services.AddSingleton<IMqttClientProvider>(sp => sp.GetRequiredService<MqttClientRegistry>());
        services.AddSingleton<MqttConnectionManager>();
        services.AddSingleton<IMqttPublisher, MqttPublisher>();
        services.AddSingleton<MqttSubscriber>();
        services.AddSingleton<HomeAssistantDiscovery>();

        // Der Experten-Modus wirkt zur Laufzeit auf MQTT und Discovery
        // (Aufgabe 10.13). Der Koordinator hört auf das Ereignis der
        // Laufzeit-Einstellungen und gilt für alle drei betroffenen Dienste.
        //
        // Er wird als Hosted-Service registriert, damit der Host ihn beim
        // Start **erzeugt**: ein reines Singleton entstünde erst, wenn jemand
        // es anfordert - und niemand fordert es an. Bei MQTT:Enabled=false
        // gibt es keine Topics und keine Discovery; dann entfällt er.
        services.AddSingleton<ExpertModeCoordinator>();
        services.AddSingleton<HardwareAvailabilityGate>();
        services.AddSingleton<MqttStatePublisher>();
        services.AddSingleton<DerivedValueService>();
        services.AddSingleton<MqttStatusPublisher>();
        services.AddSingleton<HomeAssistantBirthHandler>();

        // Die Reihenfolge der Registrierung ist die Reihenfolge der
        // Ausführung nach jedem Connect. Der Status (Availability) kommt
        // bewusst **vor** der Discovery: Home Assistant legt die Entitäten
        // dann mit einem bereits bekannten Health-Status an. Stünde er
        // danach, warten die Entitäten die 127 Discovery-Nachrichten lang
        // auf ihre Availability.
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<MqttSubscriber>());
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<MqttStatusPublisher>());
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<HardwareAvailabilityGate>());
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<HomeAssistantDiscovery>());
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<MqttStatePublisher>());
        services.AddSingleton<IMqttConnectionHandler>(sp => sp.GetRequiredService<HomeAssistantBirthHandler>());

        if (startBackgroundServices && mqttEnabled)
        {
            // Der Koordinator des Experten-Modus hat keine eigene Schleife -
            // er muss nur **existieren**, damit das Ereignis abonniert ist.
            services.AddHostedService(sp => sp.GetRequiredService<ExpertModeCoordinator>());

            // Das Gate startet **vor** dem Werte-Publisher: es muss die
            // Baugruppen kennen, bevor die ersten Werte publiziert werden.
            services.AddHostedService(sp => sp.GetRequiredService<HardwareAvailabilityGate>());
            services.AddHostedService(sp => sp.GetRequiredService<MqttStatePublisher>());
            services.AddHostedService(sp => sp.GetRequiredService<DerivedValueService>());
            services.AddHostedService(sp => sp.GetRequiredService<MqttStatusPublisher>());
            services.AddHostedService(sp => sp.GetRequiredService<MqttConnectionManager>());
        }

        return services;
    }

    /// <summary>
    /// Ermittelt das Datenverzeichnis (Schreibzähler, später die Setup-Konfiguration).
    /// </summary>
    /// <param name="contentRootPath">Der Arbeitsverzeichnis-Pfad.</param>
    /// <param name="configuration">Die Konfiguration.</param>
    /// <returns>Der absolute Pfad.</returns>
    private static string ResolveDataDirectory(string contentRootPath, IConfiguration configuration)
    {
        var configured = configuration.GetSection(GatewayOptions.SectionName)[nameof(GatewayOptions.DataDirectory)]
            ?? new GatewayOptions().DataDirectory;

        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(contentRootPath, configured);
    }
}
