using Benson.Core.Models;
using Benson.Linux.Platform.Vision;
using NUnit.Framework;

namespace Benson.Linux.Tests;

/// <summary>A 1600x900 screen: left half white, right half mid-grey.</summary>
internal sealed class FakeFrameSource : IFrameSource
{
    public const int W = 1600, H = 900;
    public int Captures;
    public string Name => "fake";
    public bool IsAvailable => true;
    public IReadOnlyList<RectD> Displays() => [new RectD(0, 0, W, H)];

    public RawFrame? Capture(RectD region, byte[]? reuse = null)
    {
        Interlocked.Increment(ref Captures);
        var clip = region.Intersect(new RectD(0, 0, W, H));
        int x0 = (int)clip.X, y0 = (int)clip.Y, w = (int)clip.Width, h = (int)clip.Height;
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = x0 + x < W / 2 ? (byte)255 : (byte)128;
                int i = (y * w + x) * 4;
                buf[i] = buf[i + 1] = buf[i + 2] = v;
                buf[i + 3] = 255;
            }
        return new RawFrame { Bgra = buf, Width = w, Height = h, Stride = w * 4, Bounds = clip };
    }

    public void Dispose() { }
}

internal sealed class FakeOwnWindows(IReadOnlyList<RectD> rects) : IOwnWindowsProvider
{
    public IReadOnlyList<RectD> OwnWindowRects() => rects;
    public Task<IAsyncDisposable?> HideForCaptureAsync(CancellationToken ct) => Task.FromResult<IAsyncDisposable?>(null);
}

[TestFixture]
public sealed class VisionTests
{
    private static byte PixelAt(CapturedFrame frame, double logicalX, double logicalY)
    {
        using var bmp = Imaging.Decode(frame.JpegData)!;
        var p = frame.ToImagePoint(logicalX, logicalY);
        return bmp.GetPixel((int)p.X, (int)p.Y).Red;
    }

    [Test]
    public async Task Capture_EncodesAScaledJpeg_WithCoordinatesBackToTheScreen()
    {
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => []);
        var frame = await engine.CaptureActiveContextAsync(privacyShieldEnabled: false, maxWidth: 800);
        Assert.That(frame.JpegData.Take(2), Is.EqualTo(new byte[] { 0xFF, 0xD8 }));
        Assert.That(frame.LogicalBounds, Is.EqualTo(new RectD(0, 0, 1600, 900)));
        Assert.That(frame.EncodedSize, Is.EqualTo(new SizeD(800, 450)));
        Assert.That(frame.ToLogicalPoint(400, 225), Is.EqualTo(new PointD(800, 450)));
        Assert.That(PixelAt(frame, 200, 200), Is.GreaterThan(240));
        Assert.That(PixelAt(frame, 1400, 200), Is.InRange(110, 145));
    }

    [Test]
    public async Task PrivacyBlockedWindowsAndPasswordFieldsAreMasked()
    {
        var blocked = new RectD(100, 100, 300, 200);
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => [blocked]);
        var frame = await engine.CaptureActiveContextAsync(privacyShieldEnabled: true, secureFieldGlobalRects: [new RectD(1000, 500, 200, 40)], maxWidth: 1600);
        Assert.That(PixelAt(frame, 250, 200), Is.LessThan(30), "blocked app window");
        Assert.That(PixelAt(frame, 1100, 520), Is.LessThan(30), "password field");
        Assert.That(PixelAt(frame, 600, 600), Is.GreaterThan(240), "the rest of the screen");
        Assert.That(frame.RedactedCount, Is.GreaterThanOrEqualTo(2));

        var open = await engine.CaptureActiveContextAsync(privacyShieldEnabled: false, maxWidth: 1600);
        Assert.That(PixelAt(open, 250, 200), Is.GreaterThan(240), "the shield can be turned off");
    }

    [Test]
    public async Task BensonsOwnWindowsAreMaskedWhenTheyCannotBeHidden()
    {
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => []);
        engine.SetOwnWindowsProvider(new FakeOwnWindows([new RectD(650, 0, 300, 50)]));
        var frame = await engine.CaptureActiveContextAsync(privacyShieldEnabled: false, maxWidth: 1600);
        Assert.That(PixelAt(frame, 700, 20), Is.LessThan(30));
    }

    [Test]
    public async Task MasksAndBadgesCanBeAddedAfterCapture()
    {
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => []);
        var frame = await engine.CaptureActiveContextAsync(privacyShieldEnabled: false, maxWidth: 1600);
        var masked = await engine.ApplyMasksAndReencodeAsync(frame, [new RectD(1200, 600, 200, 200)], [new SoMBadge(7, new RectD(100, 100, 80, 30))]);
        Assert.That(PixelAt(masked, 1300, 700), Is.LessThan(30));
        Assert.That(masked.RedactedCount, Is.EqualTo(frame.RedactedCount + 1));
        Assert.That(masked.DHash, Is.Not.EqualTo(0UL));
    }

    [Test]
    public void RegionLuminanceAndRoiHashUseLiveCaptures()
    {
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => []);
        Assert.That(engine.RegionLuminance(new RectD(10, 10, 50, 50)), Is.GreaterThan(0.95));
        Assert.That(engine.RegionLuminance(new RectD(1300, 10, 50, 50)), Is.InRange(0.4, 0.6));
        Assert.That(engine.CurrentRoiHash(new PointD(800, 450), 160), Is.Not.EqualTo(0UL));
    }

    [Test]
    public async Task ActiveWindowCropIsUsedWhenAsked()
    {
        using var engine = new LinuxScreenVisionEngine(new FakeFrameSource(), _ => []);
        engine.SetFrontWindowProvider(() => new RectD(200, 100, 800, 600), () => false);
        var frame = await engine.CaptureActiveContextAsync(preferActiveWindow: true, privacyShieldEnabled: false, maxWidth: 1600);
        Assert.That(frame.IsWindowCrop, Is.True);
        Assert.That(frame.LogicalBounds, Is.EqualTo(new RectD(200, 100, 800, 600)));
    }
}
