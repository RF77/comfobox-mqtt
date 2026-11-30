using ComfoBox.Bacnet;
using ComfoBox.Gateway.Api.Models;
using ComfoBox.Gateway.Bacnet;
using ComfoBox.Gateway.Configuration;

namespace ComfoBox.Gateway.Api;

/// <summary>
/// Übersetzt den Verbindungszustand in das API-Modell.
/// </summary>
/// <remarks>
/// <c>/api/status</c> und die steuernden Endpunkte liefern **dasselbe**
/// Modell - die Oberfläche muss nach dem Aussetzen nicht neu laden, um den
/// neuen Zustand zu sehen.
/// </remarks>
internal static class BacnetStatusMapper
{
    /// <summary>
    /// Erzeugt das Statusmodell.
    /// </summary>
    /// <param name="connection">Der Verbindungszustand.</param>
    /// <param name="serial">Die laufenden Parameter der Schnittstelle.</param>
    /// <param name="options">Die BACnet-Einstellungen.</param>
    public static BacnetStatusDto From(
        BacnetConnectionController connection,
        SerialPortSettings serial,
        BacnetOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(serial);
        ArgumentNullException.ThrowIfNull(options);

        var status = connection.Status;

        return new BacnetStatusDto
        {
            Connected = connection.IsOnline,

            // Der **laufende** Port - nicht der aus der Datei. Nach einem
            // Portwechsel steht hier der neue Wert (Befund B17).
            Port = serial.PortName,
            Simulated = options.Simulation,
            LastError = status.LastError,
            Enabled = connection.Enabled,
            State = status.State.ToStatusString(),
            Since = status.Since,
            LastSuccessAt = status.LastSuccessAt,
            NextRetryAt = status.NextRetryAt,
            RetryAttempt = status.RetryAttempt,
            LastErrorMessage = status.LastErrorMessage,
            ThisStation = options.ThisStation,
            MaxMaster = options.MaxMaster,
            TxFrames = status.TxFrames,
            RxFrames = status.RxFrames,
        };
    }
}
