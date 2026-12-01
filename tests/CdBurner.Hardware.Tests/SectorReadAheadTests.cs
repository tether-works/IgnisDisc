using System.IO;
using CdBurner.Hardware.NativeWriting;
using Xunit;

namespace CdBurner.Hardware.Tests;

public sealed class SectorReadAheadTests
{
    private const int SectorSize = 4;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>A source of <paramref name="count"/> sectors, each holding its own index.</summary>
    private static SectorReadAhead.SectorSource Numbered(int count, Action<int>? onSector = null)
    {
        int next = 0;
        return sector =>
        {
            if (next == count) return false;
            onSector?.Invoke(next);
            BitConverter.TryWriteBytes(sector, next);
            next++;
            return true;
        };
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the read-ahead.");
            Thread.Sleep(1);
        }
    }

    [Fact]
    public void Take_ReturnsEverySectorOnceInOrder_AcrossTheRingsWrapPoint()
    {
        // Capacity 7 with takes of 1..5 sectors makes the ring wrap at many different offsets.
        using var ra = new SectorReadAhead(Numbered(100), SectorSize, capacitySectors: 7, "test");
        ra.Start();
        var seen = new List<int>();
        byte[] dest = new byte[5 * SectorSize];
        int ask = 1;
        while (true)
        {
            int n = ra.Take(dest, ask, _ => { }, CancellationToken.None);
            if (n == 0) break;
            for (int i = 0; i < n; i++) seen.Add(BitConverter.ToInt32(dest, i * SectorSize));
            ask = ask % 5 + 1;
        }

        Assert.Equal(Enumerable.Range(0, 100), seen);
        Assert.Equal(0, ra.Take(dest, 3, _ => { }, CancellationToken.None)); // stays ended
        Assert.Equal(0.0, ra.FillPercent);
    }

    [Fact]
    public void Take_WaitsForTheFullCount_UnlessTheSourceEnds()
    {
        using var ra = new SectorReadAhead(Numbered(10), SectorSize, capacitySectors: 64, "test");
        ra.Start();
        byte[] dest = new byte[8 * SectorSize];
        Assert.Equal(8, ra.Take(dest, 8, _ => { }, CancellationToken.None));
        Assert.Equal(2, ra.Take(dest, 8, _ => { }, CancellationToken.None)); // only 2 left: returned once the source ended
        Assert.Equal(0, ra.Take(dest, 8, _ => { }, CancellationToken.None));
    }

    [Fact]
    public void FillPercent_IsQueuedSectorsOverCapacity_AndTheReaderStopsWhenFull()
    {
        int calls = 0;
        using var ra = new SectorReadAhead(Numbered(1000, _ => Interlocked.Increment(ref calls)), SectorSize, capacitySectors: 10, "test");
        ra.Start();
        WaitUntil(() => ra.FillPercent >= 100.0);
        Thread.Sleep(50);
        Assert.Equal(10, Volatile.Read(ref calls)); // a full queue holds the reader: nothing read beyond the capacity

        byte[] dest = new byte[3 * SectorSize];
        Assert.Equal(3, ra.Take(dest, 3, _ => { }, CancellationToken.None));
        Assert.Equal(0, BitConverter.ToInt32(dest, 0));
        WaitUntil(() => ra.FillPercent >= 100.0); // refilled
        Assert.Equal(13, Volatile.Read(ref calls));
    }

    [Fact]
    public void Take_ThrowsTheReadErrorWithItsOriginalType()
    {
        int next = 0;
        using var ra = new SectorReadAhead(sector =>
        {
            if (next == 5) throw new IOException("network share went away");
            next++;
            return true;
        }, SectorSize, capacitySectors: 64, "test");
        ra.Start();
        byte[] dest = new byte[8 * SectorSize];
        var ex = Assert.Throws<IOException>(() => ra.Take(dest, 8, _ => { }, CancellationToken.None));
        Assert.Equal("network share went away", ex.Message);
    }

    [Fact]
    public void Notes_PostedByTheSource_AreWrittenOnTheTakingThread()
    {
        SectorReadAhead? ra = null;
        int sourceThread = -1;
        var source = Numbered(4, i =>
        {
            if (i == 1)
            {
                sourceThread = Environment.CurrentManagedThreadId;
                ra!.PostNote("track 1 ended early");
            }
        });
        using (ra = new SectorReadAhead(source, SectorSize, capacitySectors: 16, "test"))
        {
            ra.Start();
            var notes = new List<(string Text, int Thread)>();
            byte[] dest = new byte[4 * SectorSize];
            Assert.Equal(4, ra.Take(dest, 4, m => notes.Add((m, Environment.CurrentManagedThreadId)), CancellationToken.None));

            var note = Assert.Single(notes);
            Assert.Equal("track 1 ended early", note.Text);
            Assert.Equal(Environment.CurrentManagedThreadId, note.Thread);
            Assert.NotEqual(sourceThread, note.Thread); // read on the background thread, written on this one
        }
    }

    [Fact]
    public async Task Take_ThrowsOperationCanceled_WhileWaitingOnASlowSource()
    {
        using var gate = new ManualResetEventSlim(false);
        var ra = new SectorReadAhead(_ => { gate.Wait(); return false; }, SectorSize, capacitySectors: 8, "test");
        ra.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        byte[] dest = new byte[SectorSize];
        Assert.ThrowsAny<OperationCanceledException>(() => ra.Take(dest, 1, _ => { }, cts.Token));

        gate.Set(); // Dispose waits for the read in progress, as the caller then disposes the source
        await Task.Run(ra.Dispose).WaitAsync(Patience);
    }

    [Fact]
    public async Task Dispose_StopsAReaderWaitingOnAFullQueue()
    {
        var ra = new SectorReadAhead(Numbered(int.MaxValue), SectorSize, capacitySectors: 4, "test");
        ra.Start();
        WaitUntil(() => ra.FillPercent >= 100.0);
        await Task.Run(ra.Dispose).WaitAsync(Patience); // throws TimeoutException if the reader never stops
    }

    [Fact]
    public void Dispose_BeforeStart_DoesNotWait()
    {
        var ra = new SectorReadAhead(Numbered(1), SectorSize, capacitySectors: 4, "test");
        ra.Dispose();
    }
}
