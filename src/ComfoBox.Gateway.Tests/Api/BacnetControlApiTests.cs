using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ComfoBox.Bacnet;
using ComfoBox.Gateway.Bacnet;
using ComfoBox.Gateway.Configuration;
using ComfoBox.Gateway.Logging;
using ComfoBox.Gateway.Security;
using Microsoft.Extensions.DependencyInjection;

namespace ComfoBox.Gateway.Tests.Api;

/// <summary>
/// Die Tests der BACnet-Steuerendpunkte (→ ADR-016, P0/P1).
/// </summary>
public sealed class BacnetControlApiTests
{
    /// <summary>
    /// Der Status meldet den vollständigen Zustand - additiv und stabil.
    /// </summary>
    [Fact]
    public async Task Status_ReportsStateAndRetry()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        var monitor = fixture.Services.GetRequiredService<BacnetConnectionMonitor>();
        monitor.SetState(
            BacnetConnectionState.Backoff,
            "timeout",
            "Keine Antwort innerhalb von 3000 ms.",
            DateTimeOffset.UtcNow.AddSeconds(40),
            retryAttempt: 4);

        var status = await GatewayApiFixture.ReadJsonAsync(await fixture.Client.GetAsync("/api/status"));
        var bacnet = status.GetProperty("bacnet");

        // Bestehende Felder bleiben unverändert lesbar.
        Assert.False(bacnet.GetProperty("connected").GetBoolean());
        Assert.Equal("COM_TEST", bacnet.GetProperty("port").GetString());
        Assert.True(bacnet.TryGetProperty("simulated", out _));

        // Neue Felder sind additiv.
        Assert.True(bacnet.GetProperty("enabled").GetBoolean());
        Assert.Equal("backoff", bacnet.GetProperty("state").GetString());
        Assert.Equal(4, bacnet.GetProperty("retryAttempt").GetInt32());
        Assert.Equal("timeout", bacnet.GetProperty("lastError").GetString());
        Assert.True(bacnet.TryGetProperty("lastSuccessAt", out _));
        Assert.True(bacnet.TryGetProperty("since", out _));
        Assert.True(bacnet.TryGetProperty("nextRetryAt", out _));
        Assert.True(bacnet.TryGetProperty("lastErrorMessage", out _));
        Assert.True(bacnet.TryGetProperty("thisStation", out _));
        Assert.True(bacnet.TryGetProperty("maxMaster", out _));
        Assert.True(bacnet.TryGetProperty("txFrames", out _));
        Assert.True(bacnet.TryGetProperty("rxFrames", out _));
    }

    /// <summary>
    /// Aussetzen liefert den neuen Zustand und schreibt ihn in die Konfiguration.
    /// </summary>
    [Fact]
    public async Task Disable_ReturnsState_AndPersists()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        var response = await fixture.Client.PostAsync("/api/service/bacnet/disable", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await GatewayApiFixture.ReadJsonAsync(response);

        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal("disabled", body.GetProperty("state").GetString());
        Assert.False(body.GetProperty("connected").GetBoolean());

        // Der Wert steht in der config.json und überlebt einen Neustart.
        var store = fixture.Services.GetRequiredService<ConfigStore>();
        var persisted = JsonNode.Parse(await File.ReadAllTextAsync(store.FilePath))!;

        Assert.False(persisted["Bacnet"]!["Enabled"]!.GetValue<bool>());
    }

    /// <summary>
    /// Einschalten führt zurück in den Verbindungsaufbau.
    /// </summary>
    [Fact]
    public async Task Enable_ReturnsConnecting()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        await fixture.Client.PostAsync("/api/service/bacnet/disable", null);

        var response = await fixture.Client.PostAsync("/api/service/bacnet/enable", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await GatewayApiFixture.ReadJsonAsync(response);

        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.NotEqual("disabled", body.GetProperty("state").GetString());
        Assert.Equal(0, body.GetProperty("retryAttempt").GetInt32());
    }

    /// <summary>
    /// Der Neustart baut den Port wirklich neu auf - ein WhoIs allein
    /// reparierte nichts (Befund B7).
    /// </summary>
    [Fact]
    public async Task RestartEndpoint_RebuildsTransport()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        var response = await fixture.Client.PostAsync("/api/service/bacnet/restart", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        Assert.Equal(1, fixture.Bacnet.Reconnects);

        var body = await GatewayApiFixture.ReadJsonAsync(response);
        Assert.Equal(0, body.GetProperty("retryAttempt").GetInt32());
        Assert.True(body.TryGetProperty("state", out _));
    }

    /// <summary>
    /// Der alte Reconnect-Pfad bleibt als Alias erhalten.
    /// </summary>
    [Fact]
    public async Task ReconnectBacnet_IsAnAliasForRestart()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        var response = await fixture.Client.PostAsync("/api/service/reconnect/bacnet", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, fixture.Bacnet.Reconnects);
    }

    /// <summary>
    /// Alle steuernden Endpunkte verlangen Administratorrechte.
    /// </summary>
    [Theory]
    [InlineData("POST", "/api/service/bacnet/disable")]
    [InlineData("POST", "/api/service/bacnet/enable")]
    [InlineData("POST", "/api/service/bacnet/restart")]
    [InlineData("POST", "/api/service/reconnect/bacnet")]
    [InlineData("POST", "/api/service/reconnect/mqtt")]
    [InlineData("POST", "/api/diagnostics/bacnet/observe")]
    [InlineData("DELETE", "/api/diagnostics/bacnet/observe")]
    [InlineData("DELETE", "/api/diagnostics/logs")]
    public async Task ControlEndpoints_RequireAdmin(string method, string path)
    {
        await using var fixture = await GatewayApiFixture.StartAsync(
            new Dictionary<string, string?> { ["Api:RequireAuthentication"] = "true" });

        // Der Token wird **vor** der Ersteinrichtung erzeugt - danach verlangt
        // die Token-API selbst Administratorrechte.
        var created = await GatewayApiFixture.ReadJsonAsync(
            await fixture.Client.PostAsync(
                "/api/security/tokens",
                Json("{\"name\":\"leser\",\"isAdmin\":false}")));

        var token = created.GetProperty("token").GetString()!;

        fixture.SetAdmin("admin", "Passwort123!");

        var anonymous = await fixture.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // Ein Nur-Lese-Token ist angemeldet, aber kein Administrator.
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var forbidden = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var body = await GatewayApiFixture.ReadJsonAsync(forbidden);
        Assert.Equal("forbidden", body.GetProperty("error").GetString());
    }

    /// <summary>
    /// Ein Administrator darf steuern.
    /// </summary>
    [Fact]
    public async Task ControlEndpoints_AllowAdmin()
    {
        await using var fixture = await GatewayApiFixture.StartAsync(
            new Dictionary<string, string?> { ["Api:RequireAuthentication"] = "true" });

        var created = await GatewayApiFixture.ReadJsonAsync(
            await fixture.Client.PostAsync(
                "/api/security/tokens",
                Json("{\"name\":\"admin-token\",\"isAdmin\":true}")));

        var token = created.GetProperty("token").GetString()!;

        fixture.SetAdmin("admin", "Passwort123!");

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/service/bacnet/disable");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await GatewayApiFixture.ReadJsonAsync(response);
        Assert.False(body.GetProperty("enabled").GetBoolean());
    }

    /// <summary>
    /// Der Konfigurations-Endpunkt zeigt den ausgesetzten Zustand.
    /// </summary>
    [Fact]
    public async Task Das_Aussetzen_Setzt_Die_Werte_Auf_Stale()
    {
        await using var fixture = await GatewayApiFixture.StartAsync();

        var cache = fixture.Services.GetRequiredService<IValueCache>();
        cache.Update("zone.operation_mode", null);
        Assert.False(cache.IsMarkedStale("zone.operation_mode"));

        await fixture.Client.PostAsync("/api/service/bacnet/disable", null);

        Assert.True(cache.IsMarkedStale("zone.operation_mode"));
    }

    /// <summary>
    /// Erzeugt einen JSON-Body.
    /// </summary>
    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
