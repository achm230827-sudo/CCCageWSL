using System.Diagnostics;
using System.Runtime.Versioning;

[SupportedOSPlatform("windows")]
internal sealed class WindowsMarkerAudit : IAsyncDisposable
{
    private readonly string markerPath;
    private readonly string markerName;
    private readonly string phase;
    private readonly object gate = new();
    private readonly HashSet<int> seen = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task monitor;
    private long lastSample;
    private double maximumGapMs;
    private int samples;
    private int controlPid;

    internal WindowsMarkerAudit(string marker = ".artifacts/P1-14/windows-marker.exe", string phase = "P114")
    {
        markerPath = Path.GetFullPath(marker);
        markerName = Path.GetFileNameWithoutExtension(markerPath);
        this.phase = phase;
        Sample();
        if (seen.Count != 0)
        {
            stop.Dispose();
            throw new IOException("The Windows marker was already running before the observation.");
        }
        monitor = ObserveAsync();
    }

    internal async Task RunControlAsync(CancellationToken token)
    {
        using var process = Process.Start(new ProcessStartInfo(markerPath) { UseShellExecute = false, CreateNoWindow = true })
            ?? throw new IOException("The fixed Windows marker did not start.");
        controlPid = process.Id;
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 73)
        {
            throw new IOException("The fixed Windows marker did not return its control exit code.");
        }
        RequireControlOnly();
        Console.WriteLine($"{phase}_WINDOWS_CONTROL pid={controlPid} exit={process.ExitCode}");
    }

    internal void RequireControlOnly()
    {
        if (monitor.IsCompleted)
        {
            throw new IOException("The Windows marker observer is no longer running.", monitor.Exception);
        }
        Sample();
        lock (gate)
        {
            int[] extra = seen.Where(pid => pid != controlPid).Order().ToArray();
            bool controlSeen = seen.Contains(controlPid);
            Console.WriteLine($"{phase}_WINDOWS_RECORD control={controlSeen} extra={extra.Length} "
                + $"samples={samples} maxGapMs={maximumGapMs:F0}");
            if (extra.Length != 0)
            {
                throw new IOException($"The Windows marker was observed outside the authorized control (PID {string.Join(",", extra)}).");
            }
            if (!controlSeen || maximumGapMs >= 1000)
            {
                throw new IOException("The Windows observer did not cover the marker's two-second execution window.");
            }
        }
    }

    private void Sample()
    {
        lock (gate)
        {
            foreach (var process in Process.GetProcessesByName(markerName))
            {
                using (process)
                {
                    seen.Add(process.Id);
                }
            }
            long now = Stopwatch.GetTimestamp();
            if (samples != 0)
            {
                maximumGapMs = Math.Max(maximumGapMs, Stopwatch.GetElapsedTime(lastSample, now).TotalMilliseconds);
            }
            lastSample = now;
            ++samples;
        }
    }

    private async Task ObserveAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                Sample();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await monitor; }
        finally { stop.Dispose(); }
    }
}
