using Benson.Core.Vision;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class FrameBufferSlotTests
{
    [Test]
    public void Publish_HandsBackOnlyBuffersNobodyReceived()
    {
        var slot = new FrameBufferSlot();
        var a = new byte[16];
        var b = new byte[16];
        var c = new byte[16];

        Assert.That(slot.Share(), Is.Null);
        Assert.That(slot.Publish(a, shared: false), Is.Null, "nothing to replace yet");
        Assert.That(slot.Publish(b, shared: false), Is.SameAs(a), "a was never handed out");
        Assert.That(slot.Share(), Is.SameAs(b));
        Assert.That(slot.Publish(c, shared: false), Is.Null, "b was handed to a reader");
        Assert.That(slot.Publish(a, shared: false), Is.SameAs(c));
    }

    [Test]
    public void Publish_NeverHandsBackABufferThePublisherKeeps()
    {
        var slot = new FrameBufferSlot();
        var kept = new byte[8];
        var next = new byte[8];

        Assert.That(slot.Publish(kept, shared: true), Is.Null);
        Assert.That(slot.Publish(next, shared: false), Is.Null);
        Assert.That(slot.Share(), Is.SameAs(next));
    }

    [Test]
    public void Clear_DropsTheFrameWithoutHandingItBack()
    {
        var slot = new FrameBufferSlot();
        var a = new byte[8];
        slot.Publish(a, shared: false);
        slot.Clear();

        Assert.That(slot.Share(), Is.Null);
        Assert.That(slot.Publish(new byte[8], shared: false), Is.Null);
    }

    [Test]
    public void Publish_SameBufferAgainKeepsItShared()
    {
        var slot = new FrameBufferSlot();
        var a = new byte[8];
        slot.Publish(a, shared: false);
        Assert.That(slot.Share(), Is.SameAs(a));

        Assert.That(slot.Publish(a, shared: false), Is.Null);
        Assert.That(slot.Publish(new byte[8], shared: false), Is.Null, "a is still held by the reader");
    }

    [Test]
    public void Publish_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new FrameBufferSlot().Publish(null!, shared: false));
    }

    /// <summary>
    /// Runs the capture loop's pattern (fill the handed-back buffer, publish it) against readers that share frames
    /// and keep reading them outside the lock, as the OCR and hash paths do. A reader's bytes must never change.
    /// </summary>
    [Test]
    public void ConcurrentReaders_NeverSeeTheirFrameOverwritten()
    {
        const int frameBytes = 64 * 1024;
        var slot = new FrameBufferSlot();
        var gate = new object();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        int framesPublished = 0;
        int framesReused = 0;
        int readsChecked = 0;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var loop = Task.Run(() =>
        {
            byte[]? spare = null;
            byte frameId = 0;
            while (!stop.IsCancellationRequested)
            {
                frameId++;
                byte[] buffer = spare is { Length: frameBytes } ? spare : new byte[frameBytes];
                if (ReferenceEquals(buffer, spare)) framesReused++;
                spare = null;
                Array.Fill(buffer, frameId);
                lock (gate) spare = slot.Publish(buffer, shared: false);
                framesPublished++;
            }
        });

        var readers = Enumerable.Range(0, 3).Select(r => Task.Run(() =>
        {
            var rnd = new Random(r);
            while (!stop.IsCancellationRequested)
            {
                byte[]? frame;
                lock (gate) frame = slot.Share();
                if (frame is null) continue;

                byte expected = frame[0];
                for (int pass = 0; pass < 3; pass++)
                {
                    if (rnd.Next(4) == 0) Thread.Yield();
                    for (int i = 0; i < frame.Length; i += 509)
                    {
                        if (frame[i] != expected)
                        {
                            failures.Enqueue($"reader {r}: byte {i} changed from {expected} to {frame[i]}");
                            return;
                        }
                    }
                }
                Interlocked.Increment(ref readsChecked);
            }
        })).ToArray();

        Task.WaitAll([loop, .. readers]);

        Assert.That(failures, Is.Empty);
        Assert.That(readsChecked, Is.GreaterThan(0));
        Assert.That(framesPublished, Is.GreaterThan(10));
        Assert.That(framesReused, Is.GreaterThan(0), "unshared frames are filled again");
    }

    [Test]
    public void SteadyLoopWithoutReaders_PingPongsBetweenTwoBuffers()
    {
        var slot = new FrameBufferSlot();
        var seen = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        byte[]? spare = null;
        for (int tick = 0; tick < 50; tick++)
        {
            byte[] buffer = spare ?? new byte[32];
            seen.Add(buffer);
            spare = slot.Publish(buffer, shared: false);
        }
        Assert.That(seen.Count, Is.EqualTo(2));
    }
}
