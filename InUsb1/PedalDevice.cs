namespace InUsb1;

/// <summary>One reading of the pedal: connection details plus the latest report.</summary>
public sealed record PedalSnapshot(
    bool Connected,
    string Product,
    int VendorId,
    int ProductId,
    int Revision,
    int ReportLength,
    IReadOnlyList<bool> Pressed,
    IReadOnlyList<byte> Report,
    int ButtonCount,
    int AnalogFields)
{
    /// <summary>The state before a pedal is found, or after it is unplugged.</summary>
    public static PedalSnapshot Disconnected { get; } =
        new(false, "", 0, 0, 0, 0, Array.AsReadOnly(new bool[PedalDevice.PedalCount]), Array.Empty<byte>(), 0, 0);

    /// <summary>The latest input report as lowercase hex bytes, or an em dash before the first press.</summary>
    public string ReportHex => Report.Count == 0 ? "—" : string.Join(" ", Report.Select(b => b.ToString("x2")));

    /// <summary>True while the left pedal is held down.</summary>
    public bool Left => Pressed.Count > 0 && Pressed[0];

    /// <summary>True while the middle pedal is held down.</summary>
    public bool Middle => Pressed.Count > 1 && Pressed[1];

    /// <summary>True while the right pedal is held down.</summary>
    public bool Right => Pressed.Count > 2 && Pressed[2];
}

/// <summary>
/// Finds the IN-USB-1 and listens for the reports it sends when a switch changes.
/// Dispose it to stop the background reader.
/// </summary>
public sealed class PedalDevice : IDisposable
{
    /// <summary>USB vendor ID of the IN-USB-1.</summary>
    public const int VendorId = 0x05F3;

    /// <summary>USB product ID of the IN-USB-1.</summary>
    public const int ProductId = 0x00FF;

    /// <summary>Number of switches on the pedal.</summary>
    public const int PedalCount = 3;

    private volatile PedalSnapshot _snapshot = PedalSnapshot.Disconnected;
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _startLock = new();
    private readonly object _changedLock = new();
    private Action<PedalSnapshot>? _changed;
    private volatile Thread? _thread;
    private volatile bool _disposed;

    /// <summary>
    /// The latest reading. Safe to read from any thread. The first read starts the background
    /// reader. Starts disconnected, then starts all pedals released when the pedal is found;
    /// each report replaces that state.
    /// </summary>
    public PedalSnapshot Snapshot
    {
        get
        {
            EnsureStarted();
            return _snapshot;
        }
    }

    /// <summary>
    /// Raised on the background reader thread when the pedal connects, sends a report, or is
    /// unplugged. Adding the first handler starts the reader, so subscribing straight after
    /// construction catches the initial connection. It is not replayed to later subscribers, so
    /// read <see cref="Snapshot"/> for the current state. Keep handlers quick; an exception they
    /// throw is ignored.
    /// </summary>
    public event Action<PedalSnapshot>? Changed
    {
        add
        {
            lock (_changedLock) _changed += value;
            EnsureStarted();
        }
        remove
        {
            lock (_changedLock) _changed -= value;
        }
    }

    /// <summary>
    /// Creates a reader that starts on first use (reading <see cref="Snapshot"/> or adding a
    /// <see cref="Changed"/> handler) and reconnects automatically when the pedal is replugged.
    /// </summary>
    public PedalDevice()
    {
    }

    private void EnsureStarted()
    {
        if (_thread != null || _disposed) return;
        lock (_startLock)
        {
            if (_thread != null || _disposed) return;
            var thread = new Thread(ReadLoop) { IsBackground = true, Name = "IN-USB-1 reader" };
            _thread = thread;
            thread.Start();
        }
    }

    private void ReadLoop()
    {
        CancellationToken cancel = _cancel.Token;
        HidPedal? pedal = null;
        while (!cancel.IsCancellationRequested)
        {
            if (pedal == null)
            {
                pedal = HidPedal.TryOpen(out _);
                if (pedal == null)
                {
                    _snapshot = PedalSnapshot.Disconnected;
                    if (cancel.WaitHandle.WaitOne(700)) break;
                    continue;
                }
                // The pedal stays silent while idle, so it starts released and each report replaces that state.
                Publish(pedal.ToSnapshot(Array.Empty<byte>(), new bool[PedalCount]));
            }

            try
            {
                byte[] report = pedal.ReadReport(cancel);
                Publish(pedal.ToSnapshot(report, pedal.Decode(report)));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                pedal.Dispose();
                pedal = null;
                Publish(PedalSnapshot.Disconnected);
                if (cancel.WaitHandle.WaitOne(250)) break;
            }
        }
        pedal?.Dispose();
    }

    private void Publish(PedalSnapshot snapshot)
    {
        _snapshot = snapshot;
        Action<PedalSnapshot>? handlers;
        lock (_changedLock) handlers = _changed;
        if (handlers == null) return;

        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((Action<PedalSnapshot>)subscriber)(snapshot);
            }
            catch
            {
                // shortcut: listener failures are swallowed so a bad subscriber cannot stop the reader; add a diagnostics hook if consumers need to see them.
            }
        }
    }

    /// <summary>Stops the background reader and releases the pedal. Safe to call more than once.</summary>
    public void Dispose()
    {
        _disposed = true;
        _cancel.Cancel();
        Thread? thread = _thread;
        if (thread != null && thread.IsAlive) thread.Join(3000);
    }
}
