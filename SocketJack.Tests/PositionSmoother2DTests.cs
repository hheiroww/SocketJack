using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Net;

namespace SocketJack.Tests;

[TestClass]
public sealed class PositionSmoother2DTests
{
    private static void At(PositionSmoother2D stream, double time, double expectedX, double expectedY)
    {
        Assert.IsTrue(stream.TrySample(time, out double x, out double y));
        Assert.AreEqual(expectedX, x, 1e-8);
        Assert.AreEqual(expectedY, y, 1e-8);
    }

    [TestMethod]
    public void InterpolatesByArrivalTimeThroughUnevenIntervalsAndHistoryWrap()
    {
        var stream = new PositionSmoother2D(50, 0, 0);
        Assert.IsFalse(stream.TrySample(0, out _, out _));
        Assert.IsTrue(stream.Observe(0, 0, 10, 10));
        At(stream, 0, 10, 10);
        stream.Observe(1, 80, 90, -30);
        stream.Observe(3, 100, 130, -50);
        At(stream, 100, 60, -15);
        At(stream, 140, 110, -40);
        At(stream, 160, 130, -50);
        for (int i = 4; i < 100; i++) stream.Observe(i, i * 50, i * 2, i * 4);
        At(stream, 4975, 197, 394);
    }

    [TestMethod]
    public void ExtrapolatesBrieflyThenReturnsToTheReceivedPosition()
    {
        var stream = new PositionSmoother2D(0, 40, 0);
        stream.Observe(0, 0, 2, 5);
        stream.Observe(1, 100, 12, -5);
        At(stream, 120, 14, -7);
        At(stream, 140, 16, -9);
        At(stream, 160, 14, -7);
        At(stream, 180, 12, -5);
        At(stream, 900, 12, -5);
        stream.Observe(2, 950, 8, 1);
        At(stream, 960, 8, 1);
    }

    [TestMethod]
    public void PacketBurstsCannotProduceUnboundedVelocity()
    {
        var stream = new PositionSmoother2D(0, 50, 0);
        stream.Observe(0, 50, 1, 2);
        stream.Observe(1, 50.001, 2, 3);
        Assert.IsTrue(stream.Observe(2, 50.001, 4, 5));
        At(stream, 51, 7, 8);
        stream.Observe(3, 60, 4, 5);
        At(stream, 61, 4, 5);
        stream.Observe(4, 70, double.MaxValue, -double.MaxValue);
        At(stream, 90, double.MaxValue, -double.MaxValue);
    }

    [TestMethod]
    public void FilterCorrectionIsIndependentOfFrameCountForAStationaryTarget()
    {
        foreach (int step in new[] { 1, 5, 25, 50 })
        {
            var stream = new PositionSmoother2D(0, 0, 50);
            stream.Observe(0, 0, 0, 100);
            At(stream, 0, 0, 100);
            stream.Observe(1, 1, 100, 0);
            for (int time = step; time < 50; time += step)
                Assert.IsTrue(stream.TrySample(time, out _, out _));
            At(stream, 50, 50, 50);
            At(stream, 50, 50, 50);
            At(stream, 40, 50, 50);
            At(stream, 100, 75, 25);
            At(stream, 600, 100, 0);
        }
    }

    [TestMethod]
    public void SnapAndResetDoNotDrawBetweenIndependentPositions()
    {
        var stream = new PositionSmoother2D(snapDistance: 5);
        stream.Observe(8, 20, 0, 0);
        At(stream, 20, 0, 0);
        stream.Observe(9, 30, 3, 4);
        At(stream, 30, 3, 4);
        At(stream, 90, 3, 4);
        stream.Reset();
        Assert.IsFalse(stream.TrySample(120, out _, out _));
        Assert.IsTrue(stream.Observe(0, 0, -1, 1));
        At(stream, 0, -1, 1);
    }

    [TestMethod]
    public void UnevenUpdatesReduceFrameJitterAndSettleAfterTheLastPacket()
    {
        int[] arrivals = [0, 120, 210, 315, 390, 480, 602, 670, 800, 875, 951, 1080, 1180, 1250,
            1390, 1480, 1580, 1680, 1780, 1920, 2000];
        var stream = new PositionSmoother2D();
        int next = 0;
        double raw = 0, shown = 0, rawVariance = 0, shownVariance = 0, largestError = 0;
        for (int frame = 0; frame <= 2000; frame += 16)
        {
            double previousRaw = raw, previousShown = shown;
            while (next < arrivals.Length && arrivals[next] <= frame)
            {
                raw = next * 10;
                stream.Observe(next, arrivals[next], raw, 0);
                next++;
            }
            Assert.IsTrue(stream.TrySample(frame, out shown, out _));
            if (frame == 0) continue;
            // A constant-speed pointer moves 1.6 units per 16 ms frame.
            rawVariance += Math.Pow(raw - previousRaw - 1.6, 2);
            shownVariance += Math.Pow(shown - previousShown - 1.6, 2);
            largestError = Math.Max(largestError, Math.Abs(shown - frame / 10d));
        }
        Assert.IsTrue(shownVariance < rawVariance / 4);
        Assert.IsTrue(largestError < 15);
        At(stream, 2600, 200, 0);
    }

    [TestMethod]
    public void InvalidOrDelayedUpdatesDoNotPoisonTheStream()
    {
        var stream = new PositionSmoother2D(0, 0, 0);
        Assert.IsFalse(stream.Observe(-1, 0, 0, 0));
        Assert.IsTrue(stream.Observe(1, 30, 5, 6));
        Assert.IsFalse(stream.Observe(1, 31, 7, 8));
        Assert.IsFalse(stream.Observe(0, 33, 7, 8));
        Assert.IsFalse(stream.Observe(2, 29, 7, 8));
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.IsFalse(stream.Observe(2, 32, invalid, 0));
            Assert.IsFalse(stream.Observe(2, 32, 0, invalid));
            Assert.IsFalse(stream.Observe(2, invalid, 0, 0));
            Assert.IsFalse(stream.TrySample(invalid, out _, out _));
        }
        At(stream, 35, 5, 6);
        Assert.IsTrue(stream.Observe(2, 36, 7, 8));
        At(stream, 36, 7, 8);
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new PositionSmoother2D(-1));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new PositionSmoother2D(0, double.NaN));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new PositionSmoother2D(0, 0, double.PositiveInfinity));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new PositionSmoother2D(snapDistance: 0));
    }
}
