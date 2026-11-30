using ComfoBox.Bacnet.Serialize;
using Microsoft.Extensions.Logging.Abstractions;

namespace ComfoBox.Bacnet.Tests;

/// <summary>
/// Tests für Busruhe, Reconnect-Backoff und die Probe (→ ADR-016).
/// </summary>
/// <remarks>
/// Die Tests laufen ohne Hardware: der serielle Port ist eine Attrappe, die
/// geschriebenen Bytes bleiben prüfbar. Die kurzen Backoff-Zeiten der Tests
/// sind Absicht - geprüft wird das **Verhalten**, nicht die Sekunden.
/// </remarks>
public sealed class BacnetResilienceTests
{
    private static readonly BacnetAddress Target = new(BacnetAddressTypes.MSTP, 0, [1]);

    /// <summary>
    /// Ein Frame mit gültiger NPDU (Priorität normal, ohne Antwortbit).
    /// </summary>
    private static byte[] Payload() =>
    [
        (byte)BacnetNpduControls.PriorityNormalMessage,
        0x05,
        0x00,
        0x00,
        0x01,
        0x0C,
        0x02,
        0x00,
        0x00,
        0x01,
    ];

    private static BacnetMstpTransport CreateTransport(
        FakeSerialPortFactory factory,
        BacnetMstpOptions? options = null,
        BacnetConnectionMonitor? monitor = null)
        => new(
            factory,
            options ?? new BacnetMstpOptions { ThisStation = 3 },
            NullLogger<BacnetMstpTransport>.Instance,
            observer: null,
            monitor);

    /// <summary>
    /// Wartet, bis die Bedingung erfüllt ist (mit Zeitlimit).
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string message, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail(message);
    }

    /// <summary>
    /// Im Zustand <c>disabled</c> wird kein Frame eingereiht - und der Port
    /// gar nicht erst geöffnet.
    /// </summary>
    [Fact]
    public async Task SendAsync_WhenDisconnected_DoesNotQueue()
    {
        var monitor = new BacnetConnectionMonitor();
        monitor.SetState(
            BacnetConnectionState.Disabled,
            "disabled_by_user",
            "BACnet ist ausgesetzt (Wartung).");

        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(factory, monitor: monitor);

        var payload = Payload();
        var result = await transport.SendAsync(
            payload,
            0,
            payload.Length,
            Target,
            waitForTransmission: true,
            timeout: 5000,
            CancellationToken.None);

        Assert.Equal(BacnetTransportResults.Disconnected, result);
        Assert.Empty(factory.Created);
        Assert.Equal(0, monitor.Status.TxFrames);
    }

    /// <summary>
    /// Im Zustand <c>backoff</c> wird nichts geschrieben (Busruhe).
    /// </summary>
    [Fact]
    public async Task NoFramesWritten_DuringBackoff()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(factory);

        try
        {
            transport.Probe = _ => Task.FromResult(false);
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.State == BacnetConnectionState.Backoff,
                "Der Transport muss nach einer fehlgeschlagenen Probe in den Backoff gehen.");

            var port = factory.Last!;
            var writtenBefore = port.Written.Length;

            var payload = Payload();
            var result = await transport.SendAsync(
                payload,
                0,
                payload.Length,
                Target,
                waitForTransmission: true,
                timeout: 5000,
                CancellationToken.None);

            Assert.Equal(BacnetTransportResults.Disconnected, result);
            Assert.Equal(writtenBefore, factory.Last!.Written.Length);
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Eine fehlgeschlagene Probe schließt den Port und führt in den Backoff.
    /// </summary>
    [Fact]
    public async Task ProbeTimeout_ClosesPort_AndEntersBackoff()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(
            factory,
            new BacnetMstpOptions
            {
                ThisStation = 3,
                ProbeTimeout = TimeSpan.FromMilliseconds(100),
                ReconnectDelay = TimeSpan.FromMilliseconds(50),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(100),
            });

        try
        {
            transport.Probe = async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return false;
            };

            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.State is BacnetConnectionState.Backoff or BacnetConnectionState.Faulted,
                "Eine Probe ohne Antwort muss in den Backoff führen.");

            Assert.NotNull(transport.Monitor.Status.NextRetryAt);
            Assert.True(transport.Monitor.Status.RetryAttempt >= 1);
            Assert.True(factory.Last!.CloseCount >= 1, "Der Port muss nach der fehlgeschlagenen Probe geschlossen werden.");
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Das Öffnen des Ports setzt den Backoff **nicht** zurück.
    /// </summary>
    /// <remarks>
    /// Befund B1: Der Zähler wurde beim Öffnen zurückgesetzt - bei
    /// vorhandenem Adapter und totem Bus öffnete der Gateway deshalb alle 5 s
    /// neu und störte den Ring der Wandsteuereinheit.
    /// </remarks>
    [Fact]
    public async Task Backoff_DoesNotResetOnPortOpen()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(
            factory,
            new BacnetMstpOptions
            {
                ThisStation = 3,
                ProbeTimeout = TimeSpan.FromMilliseconds(50),
                ReconnectDelay = TimeSpan.FromMilliseconds(30),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(60),
                ReconnectJitterPercent = 0,
            });

        try
        {
            // Der Port geht auf, der Bus antwortet aber nie.
            transport.Probe = _ => Task.FromResult(false);
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.Status.RetryAttempt >= 2,
                "Der Versuchszähler muss über mehrere Fehlversuche steigen - das Öffnen darf ihn nicht zurücksetzen.",
                seconds: 10);

            Assert.NotEqual(BacnetConnectionState.Online, transport.Monitor.State);
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Ein kurzer Erfolg direkt nach dem Öffnen setzt den Zähler nicht zurück.
    /// </summary>
    [Fact]
    public async Task Backoff_ResetsAfterStableOnline()
    {
        var policy = new BacnetReconnectPolicy(
            new BacnetMstpOptions
            {
                ReconnectDelay = TimeSpan.FromSeconds(5),
                MaxReconnectDelay = TimeSpan.FromSeconds(300),
                StableOnlineResetAfter = TimeSpan.FromSeconds(300),
                StableOnlineResetAfterAccesses = 5,
            },
            new Random(4711));

        policy.NextAttempt();
        policy.NextAttempt();
        Assert.Equal(2, policy.Attempt);

        var onlineSince = DateTimeOffset.UtcNow;

        // Zu wenige bestätigte Zugriffe: kein Reset.
        Assert.False(policy.ResetIfStable(onlineSince, 4, onlineSince + TimeSpan.FromSeconds(600)));

        // Zu kurz online: kein Reset.
        Assert.False(policy.ResetIfStable(onlineSince, 5, onlineSince + TimeSpan.FromSeconds(299)));
        Assert.Equal(2, policy.Attempt);

        // 300 s und fünf Zugriffe: Reset.
        Assert.True(policy.ResetIfStable(onlineSince, 5, onlineSince + TimeSpan.FromSeconds(300)));
        Assert.Equal(0, policy.Attempt);
    }

    /// <summary>
    /// Ein kurzer Erfolg nach dem Verbindungsaufbau zählt nicht als stabil.
    /// </summary>
    [Fact]
    public async Task Backoff_Teaching_ShortSuccessDoesNotReset()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(
            factory,
            new BacnetMstpOptions
            {
                ThisStation = 3,
                ProbeTimeout = TimeSpan.FromMilliseconds(50),
                ReconnectDelay = TimeSpan.FromMilliseconds(30),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(60),
                ReconnectJitterPercent = 0,
            });

        try
        {
            transport.Probe = _ => Task.FromResult(false);
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.Status.RetryAttempt >= 2,
                "Der Versuchszähler muss steigen.");

            var attempt = transport.Monitor.Status.RetryAttempt;

            // Fünf bestätigte Zugriffe - aber erst seit Millisekunden online.
            for (var i = 0; i < 5; i++)
            {
                transport.ReportBusSuccess();
            }

            Assert.Equal(attempt, transport.Monitor.Status.RetryAttempt);
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Der Backoff wächst gestaffelt und bleibt im Jitter-Fenster.
    /// </summary>
    [Fact]
    public void ReconnectBackoff_UsesJitterWithinBounds()
    {
        var policy = new BacnetReconnectPolicy(
            new BacnetMstpOptions
            {
                ReconnectDelay = TimeSpan.FromSeconds(5),
                MaxReconnectDelay = TimeSpan.FromSeconds(300),
                ReconnectJitterPercent = 20,
            },
            new Random(20261129));

        var expected = new[]
        {
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(40),
            TimeSpan.FromSeconds(80),
            TimeSpan.FromSeconds(160),
            TimeSpan.FromSeconds(300),
            TimeSpan.FromSeconds(300),
        };

        for (var attempt = 1; attempt <= expected.Length; attempt++)
        {
            Assert.Equal(expected[attempt - 1], policy.BaseDelay(attempt));

            for (var draw = 0; draw < 25; draw++)
            {
                var delay = policy.Delay(attempt);
                var lower = expected[attempt - 1] * 0.8;
                var upper = expected[attempt - 1] * 1.2;

                Assert.InRange(delay, lower, upper);
            }
        }
    }

    /// <summary>
    /// Ein manueller Neustart setzt den Zähler zurück und öffnet sofort neu.
    /// </summary>
    [Fact]
    public async Task RequestReconnect_ResetsAttemptAndConnectsImmediately()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(
            factory,
            new BacnetMstpOptions
            {
                ThisStation = 3,
                ProbeTimeout = TimeSpan.FromMilliseconds(50),

                // Ein sehr langer Backoff: ohne das Signal würde der Neuaufbau
                // praktisch nie stattfinden.
                ReconnectDelay = TimeSpan.FromSeconds(30),
                MaxReconnectDelay = TimeSpan.FromSeconds(60),
                ReconnectJitterPercent = 0,
            });

        try
        {
            transport.Probe = _ => Task.FromResult(false);
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.Status.RetryAttempt >= 1,
                "Der Transport muss in den Backoff gehen.");

            var portsBefore = factory.CreatedCount;

            transport.RequestReconnect();

            Assert.Equal(0, transport.Monitor.Status.RetryAttempt);

            await WaitUntilAsync(
                () => factory.CreatedCount > portsBefore,
                "Der Port muss sofort neu geöffnet werden.");
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Das Schließen des Ports leert die Warteschlange und beendet offene Sends.
    /// </summary>
    /// <remarks>
    /// Befund B2: Nach dem Reconnect ging ein Schwall veralteter Anfragen auf
    /// den Bus. Kein Frame darf einen Verbindungsabbruch überleben.
    /// </remarks>
    [Fact]
    public async Task ClosePort_DrainsQueue_AndCancelsOutstanding()
    {
        var monitor = new BacnetConnectionMonitor();
        monitor.SetState(BacnetConnectionState.Online, retryAttempt: 0);

        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(factory, monitor: monitor);

        try
        {
            var payload = Payload();
            var send = transport.SendAsync(
                payload,
                0,
                payload.Length,
                Target,
                waitForTransmission: true,
                timeout: 30_000,
                CancellationToken.None);

            // Der Frame liegt in der Warteschlange und wird beobachtet.
            Assert.Equal(1, monitor.Status.TxFrames);

            transport.RequestReconnect();

            var result = await send.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(BacnetTransportResults.Disconnected, result);
            Assert.True(
                await transport.WaitForAllTransmitsAsync(500, CancellationToken.None),
                "Nach dem Schließen darf kein offener Send zurückbleiben.");
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Ein „fire-and-forget"-Frame bleibt nicht in den offenen Sends liegen.
    /// </summary>
    /// <remarks>
    /// Befund B3: Bei <c>waitForTransmission: false</c> kehrte
    /// <c>SendAsync</c> vor dem Aufräumen zurück - der Frame blieb für immer
    /// in <c>_outstanding</c>.
    /// </remarks>
    [Fact]
    public async Task SendAsync_FireAndForget_DoesNotLeakOutstanding()
    {
        var factory = new FakeSerialPortFactory();
        var transport = CreateTransport(factory);

        try
        {
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.State == BacnetConnectionState.Online,
                "Der Transport muss online gehen.");

            var payload = Payload();
            var result = await transport.SendAsync(
                payload,
                0,
                payload.Length,
                Target,
                waitForTransmission: false,
                timeout: 0,
                CancellationToken.None);

            Assert.Equal(payload.Length, result);
            Assert.True(
                await transport.WaitForAllTransmitsAsync(500, CancellationToken.None),
                "Ein fire-and-forget-Frame darf nicht als offener Send gezählt werden.");
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Ein Schreibfehler wird als Fehler gemeldet - nicht als Erfolg.
    /// </summary>
    /// <remarks>
    /// Befund B15: <c>Sent</c> wurde auch nach einer Ausnahme auf
    /// „erfolgreich" gesetzt. Der Aufrufer erfuhr davon erst beim Timeout.
    /// </remarks>
    [Fact]
    public async Task SendFrame_WriteError_CompletesWithFault()
    {
        var factory = new FakeSerialPortFactory
        {
            Configure = port => port.FailOnWrite = true,
        };

        var transport = CreateTransport(factory);

        try
        {
            transport.Start();

            await WaitUntilAsync(
                () => transport.Monitor.State == BacnetConnectionState.Online,
                "Der Transport muss online gehen.");

            var send = transport.SendAsync(
                Payload(),
                0,
                Payload().Length,
                Target,
                waitForTransmission: true,
                timeout: 5000,
                CancellationToken.None);

            // Der Automat schreibt nur, wenn er den Token hat.
            factory.Last!.Enqueue(BuildToken(destination: 3, source: 1));

            var result = await send.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(BacnetTransportResults.WriteError, result);
        }
        finally
        {
            await transport.StopAsync();
        }
    }

    /// <summary>
    /// Baut einen MS/TP-Token-Frame.
    /// </summary>
    private static byte[] BuildToken(byte destination, byte source)
    {
        var frame = new byte[MSTP.MSTP_HEADER_LENGTH];
        MSTP.Encode(frame, 0, BacnetMstpFrameTypes.FRAME_TYPE_TOKEN, destination, source, 0);
        return frame;
    }
}
