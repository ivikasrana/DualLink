using System.Net.Sockets;

namespace DualLink.Core;

/// <summary>An internet path that can open TCP connections to host:port.</summary>
public abstract class Link
{
    private const int SoftFailuresBeforeDown = 3;
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    private readonly Lock gate = new();
    private int active;
    private long bytesDown;
    private long bytesUp;
    private long totalConnections;
    private long lastDown;
    private long lastUp;
    private int softFailures;
    private TimeSpan backoff = MinBackoff;
    private DateTime downUntil = DateTime.MinValue;

    protected Link(string name) => Name = name;

    public string Name { get; }
    public double Weight { get; set; } = 1;
    public bool Enabled { get; set; } = true;

    /// <summary>False when the link itself is known to be unusable (no adapter, phone not configured).</summary>
    public virtual bool Configured => true;

    public string Status { get; protected set; } = "";
    public int Active => Volatile.Read(ref active);
    public long BytesDown => Interlocked.Read(ref bytesDown);
    public long BytesUp => Interlocked.Read(ref bytesUp);
    public long TotalConnections => Interlocked.Read(ref totalConnections);
    public double DownRate { get; private set; }
    public double UpRate { get; private set; }
    public string? LastError { get; private set; }

    public bool IsDown
    {
        get { lock (gate) return DateTime.UtcNow < downUntil; }
    }

    public bool Available => Enabled && Configured && !IsDown;

    public abstract Task<Socket> ConnectAsync(string host, int port, CancellationToken ct);

    /// <summary>Lightweight reachability probe used by the health timer.</summary>
    public abstract Task<bool> ProbeAsync(CancellationToken ct);

    internal void AddDown(int n) => Interlocked.Add(ref bytesDown, n);
    internal void AddUp(int n) => Interlocked.Add(ref bytesUp, n);

    /// <summary>Sequence number of the last time this link was picked (round-robin tie-break).</summary>
    internal long LastPicked;

    internal Lease Acquire()
    {
        Interlocked.Increment(ref active);
        Interlocked.Increment(ref totalConnections);
        return new Lease(this);
    }

    internal void Release() => Interlocked.Decrement(ref active);

    internal void ReportSuccess()
    {
        lock (gate)
        {
            softFailures = 0;
            backoff = MinBackoff;
            downUntil = DateTime.MinValue;
            LastError = null;
        }
    }

    /// <summary>
    /// A failure of the path. Hard failures (phone unreachable, adapter gone) take the link out
    /// right away; soft ones (the far host refused) only after several in a row.
    /// </summary>
    internal void ReportFailure(string error, bool hard)
    {
        lock (gate)
        {
            LastError = error;
            if (!hard && ++softFailures < SoftFailuresBeforeDown) return;
            softFailures = 0;
            downUntil = DateTime.UtcNow + backoff;
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>Health probe succeeded: bring the link back early.</summary>
    internal void ReportProbeOk()
    {
        lock (gate)
        {
            if (downUntil != DateTime.MinValue)
            {
                downUntil = DateTime.MinValue;
                softFailures = 0;
            }
        }
    }

    internal void Sample(double seconds)
    {
        if (seconds <= 0) return;
        var down = BytesDown;
        var up = BytesUp;
        var downNow = (down - lastDown) / seconds;
        var upNow = (up - lastUp) / seconds;
        lastDown = down;
        lastUp = up;
        DownRate = DownRate * 0.4 + downNow * 0.6;
        UpRate = UpRate * 0.4 + upNow * 0.6;
    }

    internal sealed class Lease(Link link) : IDisposable
    {
        private int disposed;
        public Link Link { get; } = link;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) Link.Release();
        }
    }
}

/// <summary>Connection attempt failed. <see cref="LinkFault"/> says whether the path itself is broken.</summary>
public sealed class LinkConnectException(string message, bool linkFault, Exception? inner = null)
    : Exception(message, inner)
{
    public bool LinkFault { get; } = linkFault;

    /// <summary>False for failures that say nothing about the link (a name that does not exist).</summary>
    public bool Counts { get; init; } = true;
}
