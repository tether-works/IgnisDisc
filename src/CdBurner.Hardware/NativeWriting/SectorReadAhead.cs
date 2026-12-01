using System.Runtime.ExceptionServices;

namespace CdBurner.Hardware.NativeWriting;

/// <summary>
/// Reads sectors ahead of the drive on a background thread into a fixed-size queue, so that reading and decoding the
/// source (an MP3 on a network share, an image on a slow disk) goes on while the drive writes instead of between
/// WRITE commands. The queue's fill level is the host buffer shown in the burn graph, as the Windows writer's system
/// buffer is.
/// <list type="bullet">
/// <item>Only the background thread calls the source. Notes the source makes are handed to <see cref="PostNote"/> and
/// written by the caller's thread at its next <see cref="Take"/>, because the command log is not thread-safe.</item>
/// <item>A read error on the background thread is thrown again, with its original type, by the next
/// <see cref="Take"/>.</item>
/// <item><see cref="Dispose"/> stops the thread and waits for it, so the caller may dispose the source afterwards.</item>
/// </list>
/// </summary>
internal sealed class SectorReadAhead : IDisposable
{
    /// <summary>Fills one sector; returns false, writing nothing, when the source has ended.</summary>
    public delegate bool SectorSource(Span<byte> sector);

    /// <summary>16 MiB: about 6 s of audio at 16x, about 0.7 s of a DVD at 16x.</summary>
    public const int DefaultCapacityBytes = 16 * 1024 * 1024;

    private static readonly TimeSpan CancelPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly object _lock = new();
    private readonly SectorSource _source;
    private readonly byte[] _ring;
    private readonly int _sectorSize;
    private readonly int _capacity;
    private readonly Queue<string> _notes = new();
    private readonly Thread _thread;
    private int _head;   // ring index of the oldest queued sector
    private int _count;  // sectors queued
    private bool _ended;
    private bool _stopping;
    private bool _started;
    private ExceptionDispatchInfo? _fault;

    public SectorReadAhead(SectorSource source, int sectorSize, int capacitySectors, string threadName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(sectorSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacitySectors, 1);
        _source = source;
        _sectorSize = sectorSize;
        _capacity = capacitySectors;
        _ring = new byte[checked(sectorSize * capacitySectors)];
        _thread = new Thread(Run) { IsBackground = true, Name = threadName };
    }

    /// <summary>The sector count for <see cref="DefaultCapacityBytes"/>, and at least two WRITEs' worth.</summary>
    public static int CapacityFor(int sectorSize, int sectorsPerWrite) =>
        Math.Max(DefaultCapacityBytes / sectorSize, sectorsPerWrite * 2);

    public int CapacitySectors => _capacity;

    /// <summary>Queued sectors as a percentage of the capacity: the host buffer.</summary>
    public double FillPercent
    {
        get { lock (_lock) return 100.0 * _count / _capacity; }
    }

    /// <summary>Starts reading. Separate from the constructor so that the source may refer to this object.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started) throw new InvalidOperationException("The read-ahead has already started.");
            _started = true;
        }
        _thread.Start();
    }

    /// <summary>Called by the source on the background thread; <paramref name="message"/> is written at the next Take.</summary>
    public void PostNote(string message)
    {
        lock (_lock) _notes.Enqueue(message);
    }

    /// <summary>
    /// Waits until <paramref name="maxSectors"/> sectors are queued or the source has ended, copies up to that many into
    /// <paramref name="destination"/> and returns how many; 0 once the source has ended and everything was taken.
    /// Queued notes go to <paramref name="note"/> on this thread first. A read error on the background thread is thrown
    /// here; a cancelled <paramref name="ct"/> throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public int Take(Span<byte> destination, int maxSectors, Action<string> note, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSectors, 1);
        if (destination.Length < maxSectors * _sectorSize)
        {
            throw new ArgumentException($"The destination holds fewer than {maxSectors} sectors.", nameof(destination));
        }

        List<string>? notes = null;
        ExceptionDispatchInfo? fault;
        int taken = 0;
        bool cancelled = false;
        lock (_lock)
        {
            if (!_started) throw new InvalidOperationException("Start the read-ahead before taking sectors.");
            while (_count < maxSectors && !_ended && _fault == null)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                Monitor.Wait(_lock, CancelPollInterval);
            }

            if (_notes.Count > 0)
            {
                notes = new List<string>(_notes);
                _notes.Clear();
            }

            fault = _fault;
            if (!cancelled && fault == null)
            {
                taken = Math.Min(maxSectors, _count);
                int first = Math.Min(taken, _capacity - _head); // up to the end of the ring, then from its start
                _ring.AsSpan(_head * _sectorSize, first * _sectorSize).CopyTo(destination);
                if (taken > first)
                {
                    _ring.AsSpan(0, (taken - first) * _sectorSize).CopyTo(destination.Slice(first * _sectorSize));
                }
                _head = (_head + taken) % _capacity;
                _count -= taken;
                Monitor.PulseAll(_lock);
            }
        }

        if (notes != null)
        {
            foreach (string message in notes) note(message);
        }
        if (cancelled) throw new OperationCanceledException(ct);
        fault?.Throw();
        return taken;
    }

    private void Run()
    {
        byte[] sector = new byte[_sectorSize];
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    while (_count == _capacity && !_stopping)
                    {
                        Monitor.Wait(_lock);
                    }
                    if (_stopping) return;
                }

                // The source is read outside the lock, so Take can hand out queued sectors meanwhile.
                bool more = _source(sector);

                lock (_lock)
                {
                    if (!more)
                    {
                        _ended = true;
                        Monitor.PulseAll(_lock);
                        return;
                    }
                    int tail = (_head + _count) % _capacity;
                    sector.CopyTo(_ring.AsSpan(tail * _sectorSize, _sectorSize));
                    _count++;
                    Monitor.PulseAll(_lock);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _fault = ExceptionDispatchInfo.Capture(ex);
                Monitor.PulseAll(_lock);
            }
        }
    }

    public void Dispose()
    {
        bool started;
        lock (_lock)
        {
            _stopping = true;
            started = _started;
            Monitor.PulseAll(_lock);
        }
        if (started)
        {
            // Waits for a source read already in progress to return, so the caller can safely dispose the source.
            _thread.Join();
        }
    }
}
