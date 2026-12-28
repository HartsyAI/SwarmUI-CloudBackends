namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Process-wide serverless admission across owners, cards and providers, including model discovery.</summary>
internal sealed class FleetCapacity(int limit)
{
    public static readonly FleetCapacity Shared = new(ParseLimit(Environment.GetEnvironmentVariable("SWARM_CLOUD_MAX_WORKERS")));
    readonly SemaphoreSlim available = new(limit, int.MaxValue);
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

    public IDisposable TryAcquire() => available.Wait(0) ? new Reservation(available) : null;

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
