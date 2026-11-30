namespace ComfoBox.Bacnet;

/// <summary>
/// Die Ereignis-Argumente eines Zustandswechsels der BACnet-Verbindung.
/// </summary>
public sealed class BacnetStateChangedEventArgs : EventArgs
{
    /// <summary>
    /// Erzeugt die Ereignis-Argumente.
    /// </summary>
    /// <param name="previous">Der Zustand davor.</param>
    /// <param name="current">Der Zustand danach.</param>
    /// <param name="message">Die Meldung zum Wechsel (oder <c>null</c>).</param>
    public BacnetStateChangedEventArgs(
        BacnetConnectionState previous,
        BacnetConnectionState current,
        string? message)
    {
        Previous = previous;
        Current = current;
        Message = message;
    }

    /// <summary>Der Zustand davor.</summary>
    public BacnetConnectionState Previous { get; }

    /// <summary>Der Zustand danach.</summary>
    public BacnetConnectionState Current { get; }

    /// <summary>Die Meldung zum Wechsel (oder <c>null</c>).</summary>
    public string? Message { get; }
}
