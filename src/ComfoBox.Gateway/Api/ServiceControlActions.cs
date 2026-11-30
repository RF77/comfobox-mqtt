using ComfoBox.Gateway.Api.Models;
using ComfoBox.Gateway.Bacnet;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Health;
using ComfoBox.Gateway.Mqtt;
using ComfoBox.Gateway.Security;

namespace ComfoBox.Gateway.Api;

/// <summary>
/// Die Betriebssteuerung: Neustart und Verbindungen neu aufbauen.
/// </summary>
/// <remarks>
/// <para>
/// Der Neustart des Hosts läuft **in-process**: der Host beendet sich
/// kontrolliert, der Supervisor startet ihn neu (→ ADR-007).
/// </para>
/// <para>
/// Die BACnet-Steuerung baut den Port dagegen **wirklich** neu auf: sie
/// schließt ihn, setzt den Backoff auf 0 und startet die Probe. Ein
/// <c>WhoIs</c> allein reparierte nichts (Befund B7).
/// </para>
/// <para>
/// <b>Alle steuernden Endpunkte verlangen Administratorrechte</b>
/// (→ ADR-016, E4): ein ausgesetztes BACnet ist ein Wartungszustand, den nicht
/// jedes Token aufheben darf.
/// </para>
/// </remarks>
internal static class ServiceControlActions
{
    /// <summary>
    /// Registriert die Reconnect- und BACnet-Steuerendpunkte.
    /// </summary>
    /// <param name="app">Der Endpoint-Builder.</param>
    public static void MapReconnect(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/api/service/reconnect/bacnet", async (
                HttpContext context,
                ApiAccessGuard guard,
                BacnetConnectionController connection,
                SerialPortSettings serial,
                BacnetOptions options,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var denied = guard.RequireAdmin(context);
                if (denied is not null)
                {
                    return denied;
                }

                // Der Alias für /api/service/bacnet/restart: der Port wird
                // wirklich neu aufgebaut und der Backoff zurückgesetzt. Ein
                // WhoIs allein reparierte nichts (Befund B7).
                return await RestartAsync(connection, serial, options, loggerFactory, cancellationToken)
                    .ConfigureAwait(false);
            })
            .WithTags("Betrieb")
            .WithName("ReconnectBacnet")
            .Produces<BacnetStatusDto>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        app.MapPost("/api/service/bacnet/restart", async (
                HttpContext context,
                ApiAccessGuard guard,
                BacnetConnectionController connection,
                SerialPortSettings serial,
                BacnetOptions options,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var denied = guard.RequireAdmin(context);
                if (denied is not null)
                {
                    return denied;
                }

                return await RestartAsync(connection, serial, options, loggerFactory, cancellationToken)
                    .ConfigureAwait(false);
            })
            .WithTags("Betrieb")
            .WithName("RestartBacnet")
            .Produces<BacnetStatusDto>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        app.MapPost("/api/service/bacnet/disable", async (
                HttpContext context,
                ApiAccessGuard guard,
                BacnetConnectionController connection,
                SerialPortSettings serial,
                BacnetOptions options,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var denied = guard.RequireAdmin(context);
                if (denied is not null)
                {
                    return denied;
                }

                var logger = loggerFactory.CreateLogger("ComfoBox.Gateway.Api");
                var before = connection.Enabled;
                var user = guard.GetIdentity(context).Name ?? "unbekannt";

                await connection.DisableAsync(cancellationToken).ConfigureAwait(false);

                // Audit: Benutzer, Aktion (Zeitpunkt steht im Log-Eintrag).
                logger.LogInformation(
                    "BACnet wurde von {User} über die API ausgesetzt (vorher aktiv: {Before}).",
                    user,
                    before);

                return Results.Ok(BacnetStatusMapper.From(connection, serial, options));
            })
            .WithTags("Betrieb")
            .WithName("DisableBacnet")
            .Produces<BacnetStatusDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        app.MapPost("/api/service/bacnet/enable", async (
                HttpContext context,
                ApiAccessGuard guard,
                BacnetConnectionController connection,
                SerialPortSettings serial,
                BacnetOptions options,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var denied = guard.RequireAdmin(context);
                if (denied is not null)
                {
                    return denied;
                }

                var logger = loggerFactory.CreateLogger("ComfoBox.Gateway.Api");
                var before = connection.Enabled;
                var user = guard.GetIdentity(context).Name ?? "unbekannt";

                await connection.EnableAsync(cancellationToken).ConfigureAwait(false);

                logger.LogInformation(
                    "BACnet wurde von {User} über die API eingeschaltet (vorher aktiv: {Before}).",
                    user,
                    before);

                return Results.Ok(BacnetStatusMapper.From(connection, serial, options));
            })
            .WithTags("Betrieb")
            .WithName("EnableBacnet")
            .Produces<BacnetStatusDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);

        app.MapPost("/api/service/reconnect/mqtt", async (
                HttpContext context,
                ApiAccessGuard guard,
                MqttOptions options,
                MqttConnectionManager manager,
                IHealthReporter health,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var denied = guard.RequireAdmin(context);
                if (denied is not null)
                {
                    return denied;
                }

                var logger = loggerFactory.CreateLogger("ComfoBox.Gateway.Api");

                if (!options.Enabled)
                {
                    return Results.Json(
                        new ApiError
                        {
                            Error = "mqtt_disabled",
                            Message = "Die MQTT-Anbindung ist deaktiviert (Mqtt:Enabled=false).",
                        },
                        statusCode: StatusCodes.Status409Conflict);
                }

                var count = await manager.RequestReconnectAsync(cancellationToken).ConfigureAwait(false);

                logger.LogInformation("Ein MQTT-Reconnect wurde für {Count} Broker ausgelöst.", count);
                health.Report("Mqtt", HealthState.Degraded, "Die MQTT-Verbindung wird neu aufgebaut.");

                return Results.Accepted(value: new { status = "reconnecting", brokers = count });
            })
            .WithTags("Betrieb")
            .WithName("ReconnectMqtt")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiError>(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Baut den BACnet-Port neu auf und liefert den neuen Zustand.
    /// </summary>
    private static async Task<IResult> RestartAsync(
        BacnetConnectionController connection,
        SerialPortSettings serial,
        BacnetOptions options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("ComfoBox.Gateway.Api");

        try
        {
            await connection.RestartAsync(cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Ein BACnet-Neustart wurde ausgelöst (Port {Port}, Zustand {State}).",
                serial.PortName,
                connection.Status.State);

            return Results.Accepted(
                uri: null,
                value: BacnetStatusMapper.From(connection, serial, options));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Der BACnet-Neustart ist fehlgeschlagen.");

            return Results.Json(
                new ApiError
                {
                    Error = "port_open_failed",
                    Message = $"Der BACnet-Port '{serial.PortName}' konnte nicht geöffnet werden: {ex.Message}",
                },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
