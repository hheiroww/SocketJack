using System;

namespace SocketJack.Net;

/// <summary>
/// Reconstructs a remote 2D position for display between network updates.
/// Use one instance per independent stream and a single local monotonic clock
/// in milliseconds for both packet arrivals and frames. Calls are thread safe.
/// </summary>
/// <remarks>
/// The output is a visual estimate. Apply clicks and other authoritative input
/// using the received coordinates. Clamp the estimate to any application bounds.
/// </remarks>
public sealed class PositionSmoother2D
{
    private readonly struct Point
    {
        internal readonly double Time, X, Y;
        internal Point(double time, double x, double y) => (Time, X, Y) = (time, x, y);
    }

    private readonly Point[] history = new Point[32];
    private readonly double delay, prediction, halfLife, snap, restartAfter;
    private int next, count;
    private long lastSequence;
    private Point displayed;
    private bool hasFrame;

    /// <summary>Configures the delay, prediction limit and visual correction of the stream.</summary>
    /// <param name="interpolationMilliseconds">How far behind the local clock to sample the packet history.</param>
    /// <param name="extrapolationMilliseconds">Maximum time to predict beyond the latest point. Zero disables prediction.</param>
    /// <param name="halfLifeMilliseconds">Time to halve the remaining visual error. Zero disables filtering.</param>
    /// <param name="snapDistance">Distance in position units that starts a new path immediately. Infinity disables distance resets.</param>
    public PositionSmoother2D(double interpolationMilliseconds = 50, double extrapolationMilliseconds = 50,
        double halfLifeMilliseconds = 24, double snapDistance = double.PositiveInfinity)
    {
        delay = Duration(interpolationMilliseconds, nameof(interpolationMilliseconds));
        prediction = Duration(extrapolationMilliseconds, nameof(extrapolationMilliseconds));
        halfLife = Duration(halfLifeMilliseconds, nameof(halfLifeMilliseconds));
        if (!(snapDistance > 0)) throw new ArgumentOutOfRangeException(nameof(snapDistance));
        snap = snapDistance;
        restartAfter = Math.Max(500, delay + prediction * 2 + halfLife * 10);
    }

    private static double Duration(double value, string name) =>
        value >= 0 && !double.IsInfinity(value) ? value : throw new ArgumentOutOfRangeException(name);

    /// <summary>Clears history and sequence state when changing peer, session or coordinate space.</summary>
    public void Reset()
    {
        lock (history)
        {
            count = next = 0;
            hasFrame = false;
        }
    }

    /// <summary>
    /// Accepts a newer sequence and nondecreasing local arrival time. Returns false
    /// for malformed or stale input. Packets sharing an arrival time coalesce.
    /// </summary>
    public bool Observe(long sequence, double timestampMilliseconds, double x, double y)
    {
        if (sequence < 0 || timestampMilliseconds < 0 || !double.IsFinite(timestampMilliseconds) ||
            !double.IsFinite(x) || !double.IsFinite(y)) return false;

        lock (history)
        {
            var point = new Point(timestampMilliseconds, x, y);
            if (count > 0)
            {
                var last = Recent(0);
                if (sequence <= lastSequence || point.Time < last.Time) return false;
                double dx = (point.X - last.X) / snap, dy = (point.Y - last.Y) / snap;
                if (point.Time - last.Time >= restartAfter || dx * dx + dy * dy >= 1)
                {
                    count = 0;
                    hasFrame = false;
                }
                else if (point.Time == last.Time)
                {
                    history[(next + history.Length - 1) % history.Length] = point;
                    lastSequence = sequence;
                    return true;
                }
            }
            history[next] = point;
            next = (next + 1) % history.Length;
            count = Math.Min(count + 1, history.Length);
            lastSequence = sequence;
            return true;
        }
    }

    /// <summary>
    /// Samples the visual position at frame time. Returns false before the first
    /// packet or for invalid frame times. Repeated frame times yield the same filter step.
    /// </summary>
    public bool TrySample(double nowMilliseconds, out double x, out double y)
    {
        x = y = 0;
        if (!double.IsFinite(nowMilliseconds) || nowMilliseconds < 0) return false;
        lock (history)
        {
            if (count == 0) return false;
            if (!hasFrame || nowMilliseconds > displayed.Time)
            {
                var target = Reconstruct(nowMilliseconds - delay);
                double elapsed = nowMilliseconds - displayed.Time;
                double weight = !hasFrame || halfLife == 0 || elapsed >= restartAfter ||
                    nowMilliseconds - Recent(0).Time >= restartAfter
                    ? 1 : 1 - Math.Pow(0.5, elapsed / halfLife);
                displayed = new Point(nowMilliseconds, Blend(displayed.X, target.X, weight),
                    Blend(displayed.Y, target.Y, weight));
                hasFrame = true;
            }
            x = displayed.X;
            y = displayed.Y;
            return true;
        }
    }

    private Point Recent(int offset) => history[(next + history.Length - 1 - offset) % history.Length];

    private Point Reconstruct(double time)
    {
        var end = Recent(0);
        if (count == 1) return end;
        if (time > end.Time)
        {
            // Limit the lead to one observed displacement, even for a burst of
            // packets. Fade it out on silence so a stopped pointer settles back.
            double age = time - end.Time;
            double lead = Math.Min(age, 2 * prediction - age);
            if (lead <= 0) return end;
            var previous = Recent(1);
            double scale = Math.Min(1, lead / (end.Time - previous.Time));
            double x = end.X + (end.X - previous.X) * scale;
            double y = end.Y + (end.Y - previous.Y) * scale;
            return double.IsFinite(x) && double.IsFinite(y) ? new Point(time, x, y) : end;
        }
        for (int i = 1; i < count; i++)
        {
            var start = Recent(i);
            if (time >= start.Time)
            {
                double t = (time - start.Time) / (end.Time - start.Time);
                return new Point(time, Blend(start.X, end.X, t), Blend(start.Y, end.Y, t));
            }
            end = start;
        }
        return end;
    }

    private static double Blend(double from, double to, double weight)
    {
        if (weight >= 1) return to;
        if (weight <= 0) return from;
        double delta = to - from;
        return double.IsFinite(delta) ? from + weight * delta : from * (1 - weight) + to * weight;
    }
}
