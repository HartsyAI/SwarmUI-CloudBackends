namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Process-wide serverless admission across owners, cards and providers, including model discovery.</summary>
internal sealed class FleetCapacity(int limit, int hourly = int.MaxValue, int daily = int.MaxValue, Func<long> clock = null)
{
    public static readonly FleetCapacity Shared = new(ParseLimit(Environment.GetEnvironmentVariable("SWARM_CLOUD_MAX_WORKERS")),
        ParseLimit(Environment.GetEnvironmentVariable("SWARM_CLOUD_MAX_STARTS_PER_HOUR")),
        ParseLimit(Environment.GetEnvironmentVariable("SWARM_CLOUD_MAX_STARTS_PER_DAY")));
    readonly SemaphoreSlim available = new(limit, int.MaxValue);
    readonly Queue<long> hour = new(), day = new();
    readonly object gate = new();
    public int Limit => limit;
    public int Reserved => limit - available.CurrentCount;

    internal static int ParseLimit(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return int.MaxValue;
        }
        return int.TryParse(value, out int count) && count >= 0 ? count : 0;
    }

    public IDisposable TryAcquire() => TryAcquire(out _);

    // Called under gate by both the scheduler's read-only check and the actual reservation.
    bool StartLimitReached(long now)
    {
        while (hour.TryPeek(out long firstHour) && now - firstHour >= 3_600_000)
        {
            hour.Dequeue();
        }
        while (day.TryPeek(out long firstDay) && now - firstDay >= 86_400_000)
        {
            day.Dequeue();
        }
        return hour.Count >= hourly || day.Count >= daily;
    }

    internal bool CanServeAutomatically(int slots, int pending)
    {
        if (slots > 0 || pending > 0)
        {
            return true;
        }
        lock (gate)
        {
            return Limit > 0 && !StartLimitReached(clock?.Invoke() ?? Environment.TickCount64);
        }
    }

    public IDisposable TryAcquire(out bool rateLimited)
    {
        lock (gate)
        {
            long now = clock?.Invoke() ?? Environment.TickCount64;
            rateLimited = StartLimitReached(now);
            if (rateLimited || !available.Wait(0))
            {
                return null;
            }
            // A failed or withdrawn startup may already have incurred provider charges.
            if (hourly != int.MaxValue)
            {
                hour.Enqueue(now);
            }
            if (daily != int.MaxValue)
            {
                day.Enqueue(now);
            }
            return new Reservation(available);
        }
    }

    sealed class Reservation(SemaphoreSlim owner) : IDisposable
    {
        int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                owner.Release();
            }
        }
    }
}
