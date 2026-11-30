namespace ComfoBox.Bacnet;

/// <summary>
/// Die Rückgabewerte von <see cref="IBacnetTransport.SendAsync"/>.
/// </summary>
public static class BacnetTransportResults
{
    /// <summary>
    /// Der Frame wurde **nicht** eingereiht, weil der Bus nicht verbunden ist
    /// (Zustand <see cref="BacnetConnectionState.Disabled"/>,
    /// <see cref="BacnetConnectionState.Backoff"/> oder
    /// <see cref="BacnetConnectionState.Faulted"/>).
    /// </summary>
    /// <remarks>
    /// Der Client behandelt diesen Wert als **sofortigen Abbruch**: kein
    /// Retry, kein Warten auf ein Zeitfenster. Sonst würde das Polling die
    /// Wartezeit jedes Items einzeln absitzen.
    /// </remarks>
    public const int Disconnected = -1;

    /// <summary>
    /// Der Frame wurde nicht rechtzeitig auf die Schnittstelle geschrieben.
    /// </summary>
    public const int Timeout = -110;

    /// <summary>
    /// Der Frame wurde wegen eines Schreibfehlers verworfen.
    /// </summary>
    public const int WriteError = -2;
}
