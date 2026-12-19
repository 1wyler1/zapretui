using System.Net.NetworkInformation;

namespace ZapretUI.Services;

internal readonly record struct AdapterCounters(string Id, string Name, long Received, long Sent, bool Preferred);

internal static class NetworkCounters
{
    internal static AdapterCounters[] Read()
    {
        var result = new List<AdapterCounters>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var counters = adapter.GetIPStatistics();
                bool preferred = adapter.GetIPProperties().GatewayAddresses.Count > 0;
                result.Add(new(adapter.Id, adapter.Name, counters.BytesReceived, counters.BytesSent, preferred));
            }
            catch (Exception e) when (e is NetworkInformationException or NotSupportedException) { }
        }
        return result.OrderByDescending(a => a.Preferred).ThenBy(a => a.Name).ToArray();
    }
}

internal readonly record struct RatePoint(double End, double Seconds, double Down, double Up);
internal readonly record struct TrafficSummary(double Average, double Peak, double Bytes);

// Times are monotonic seconds, rates are decimal Mbit/s. A missing interval is not zero traffic.
internal sealed class TrafficHistory
{
    private readonly Queue<RatePoint> _points = new();
    private (double Time, long Received, long Sent)? _last;
    internal void Record(double time, long received, long sent)
    {
        var previous = _last;
        _last = (time, received, sent);
        while (_points.TryPeek(out var old) && old.End <= time - 900) _points.Dequeue();
        if (previous is not { } p || received < p.Received || sent < p.Sent) return;
        double seconds = time - p.Time;
        if (seconds <= 0 || seconds > 12) return;
        _points.Enqueue(new(time, seconds, (received - p.Received) * 8e-6 / seconds,
            (sent - p.Sent) * 8e-6 / seconds));
    }

    internal RatePoint[] Window(double start) => _points.Where(p => p.End > start).ToArray();

    internal static TrafficSummary Summarize(RatePoint[] points, double start, bool down)
    {
        double seconds = 0, megabits = 0, peak = 0;
        foreach (var p in points)
        {
            double length = Math.Min(p.Seconds, p.End - start);
            if (length <= 0) continue;
            double rate = down ? p.Down : p.Up;
            seconds += length;
            megabits += rate * length;
            peak = Math.Max(peak, rate);
        }
        return new(seconds > 0 ? megabits / seconds : 0, peak, megabits * 125000);
    }
}