using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WslResourceSamples : IAsyncDisposable
{
    internal const int WindowSamples = 6;
    private static readonly string[] GuestRoles = ["workload", "child", "relay", "guard"];
    private readonly StreamWriter windows;
    private readonly StreamWriter linux;
    private readonly StreamWriter vm;
    private readonly string vhd;
    private readonly Process sampler;
    private readonly Process vmmem;
    private readonly Task receive;
    private readonly Task<string> stderr;
    private readonly TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private VmTick? latest;

    private sealed record VmTick(Guid Boot, string Uptime, long Busy, long Total, long Available, long Memory, long Timestamp);

    private const string VmSampler = """
        set -eu
        export PATH=/bin:/sbin:/usr/bin:/usr/sbin
        [ "$(id -u)" = 0 ]
        [ "$(cat /etc/cccagewsl-fixture-id)" = "$1" ]
        read -r boot < /proc/sys/kernel/random/boot_id
        while :; do
            read -r uptime _ < /proc/uptime
            read -r label user nice system idle iowait irq softirq steal _ < /proc/stat
            [ "$label" = cpu ]
            busy=$((user + nice + system + irq + softirq + steal))
            total=$((busy + idle + iowait))
            memory=$(awk '$1=="MemAvailable:" {a=$2} $1=="MemTotal:" {t=$2} END {if (!a || !t) exit 1; print a,t}' /proc/meminfo)
            printf 'P117_VM %s %s %s %s %s\n' "$boot" "$uptime" "$busy" "$total" "$memory"
            sleep .25
        done
        """;

    internal WslResourceSamples(string output, string control, string vhd)
    {
        const string prefix = "CCCageWSL-P1-05-Control-";
        if (!control.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(control[prefix.Length..], "N", out var id))
        {
            throw new InvalidDataException("A verified project control distribution is required.");
        }
        var candidates = Process.GetProcessesByName("vmmem").Concat(Process.GetProcessesByName("vmmemWSL")).ToArray();
        if (candidates.Length != 1)
        {
            foreach (var candidate in candidates) { candidate.Dispose(); }
            throw new InvalidOperationException("The single shared WSL VM could not be attributed.");
        }
        vmmem = candidates[0];
        this.vhd = vhd;
        windows = File.CreateText(Path.Combine(output, "windows.csv"));
        linux = File.CreateText(Path.Combine(output, "linux.csv"));
        vm = File.CreateText(Path.Combine(output, "vm.csv"));
        windows.WriteLine("run,phase,index,elapsed_ms,read_ms,role,pid,working_set_bytes,private_bytes,cpu_ms,read_transfer_bytes,write_transfer_bytes");
        linux.WriteLine("run,phase,index,uptime_seconds,read_ms,role,pid,rss_kib,pss_kib,cpu_ns,read_bytes,write_bytes");
        vm.WriteLine("run,phase,index,elapsed_ms,pid,working_set_bytes,private_bytes,guest_uptime_seconds,busy_ticks,total_ticks,mem_available_kib,mem_total_kib,guest_age_ms,vhd_file_bytes,vhd_allocated_bytes,disk_read_sectors,disk_write_sectors");
        sampler = WslHost.StartGuard(control, VmSampler, id.ToString("D"));
        sampler.StandardInput.Close();
        stderr = sampler.StandardError.ReadToEndAsync();
        receive = ReadVmAsync();
        Console.WriteLine($"P117_VM_HOST name={vmmem.ProcessName} pid={vmmem.Id} samplerPid={sampler.Id}");
    }

    internal Guid Boot => Volatile.Read(ref latest)?.Boot ?? throw new InvalidOperationException("The guest sampler has not started.");

    internal async Task WaitForVmAsync(CancellationToken token)
    {
        if (await Task.WhenAny(first.Task, receive).WaitAsync(TimeSpan.FromSeconds(10), token) != first.Task)
        {
            await receive;
            throw new IOException("The owned VM sampler stopped before the first observation.");
        }
    }

    private async Task ReadVmAsync()
    {
        while (await sampler.StandardOutput.ReadLineAsync() is { } line)
        {
            string[] fields = Fields(line);
            if (fields.Length != 7 || fields[0] != "P117_VM")
            {
                throw new InvalidDataException("Unexpected guest VM observation.");
            }
            var tick = new VmTick(Guid.Parse(fields[1]), fields[2], long.Parse(fields[3]), long.Parse(fields[4]),
                long.Parse(fields[5]), long.Parse(fields[6]), Stopwatch.GetTimestamp());
            if (latest is { } old && (old.Boot != tick.Boot || old.Total > tick.Total))
            {
                throw new IOException("The shared guest changed during the batch.");
            }
            Volatile.Write(ref latest, tick);
            first.TrySetResult();
        }
    }

    internal void Capture(int run, string phase, int index, Stopwatch clock, int observer, int peer,
        int worker = 0, int core = 0, int launcher = 0, string[]? guest = null)
    {
        var tick = Volatile.Read(ref latest) ?? throw new IOException("Missing shared VM sample.");
        long started = Stopwatch.GetTimestamp();
        double time = clock.Elapsed.TotalMilliseconds;
        double age = Stopwatch.GetElapsedTime(tick.Timestamp, started).TotalMilliseconds;
        if (age > 1000 || receive.IsCompleted)
        {
            throw new IOException("The shared VM sample is unavailable or stale.");
        }
        vmmem.Refresh();
        long vmWorking = vmmem.WorkingSet64;
        long vmPrivate = vmmem.PrivateMemorySize64;
        if (vmWorking <= 0 || vmPrivate <= 0)
        {
            throw new IOException("The shared VM returned empty host memory counters.");
        }

        var rows = new[]
        {
            ReadProcess("gateway-management", worker), ReadProcess("mihomo-core", core), ReadProcess("wsl-launcher", launcher),
            ReadProcess("test-observer-endpoints", observer), ReadProcess("test-peer-A", peer), ReadProcess("test-vm-sampler", sampler.Id)
        };
        long vhdLength = new FileInfo(vhd).Length;
        uint low = GetCompressedFileSize(vhd, out uint high);
        int error = Marshal.GetLastPInvokeError();
        if (low == uint.MaxValue && error != 0)
        {
            throw new Win32Exception(error, "Reading the owned fixture VHD size failed.");
        }
        ulong allocated = ((ulong)high << 32) | low;
        double capture = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        foreach (var row in rows)
        {
            windows.WriteLine(Csv(run, phase, index, time, capture, row.Role, row.Pid, row.Working, row.Private,
                row.Cpu, row.Read, row.Write));
        }
        vm.WriteLine(Csv(run, phase, index, time, vmmem.Id, vmWorking, vmPrivate, tick.Uptime, tick.Busy, tick.Total,
            tick.Available, tick.Memory, age, vhdLength, allocated, guest?[5], guest?[6]));

        if (guest is not null)
        {
            double guestReadMs = (double.Parse(guest[4], CultureInfo.InvariantCulture) - double.Parse(guest[3], CultureInfo.InvariantCulture)) * 1000;
            for (int i = 0; i < GuestRoles.Length; ++i)
            {
                string[] process = guest[7 + i].Split(',');
                if (process.Length != 6 || process.Any(value => !ulong.TryParse(value, out _)))
                {
                    throw new InvalidDataException("A guest process sample was incomplete.");
                }
                linux.WriteLine(Csv(run, phase, index, guest[3], guestReadMs, GuestRoles[i], process[0], process[1], process[2],
                    process[3], process[4], process[5]));
            }
        }
        if (index == WindowSamples)
        {
            windows.Flush();
            vm.Flush();
            linux.Flush();
        }
    }

    internal static string[] Fields(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    internal static string Csv(params object?[] fields) => string.Join(',', fields.Select(field =>
        field is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : field?.ToString()));

    private static ProcessReading ReadProcess(string role, int pid)
    {
        if (pid == 0)
        {
            return new(role, 0, 0, 0, 0, 0, 0);
        }
        using var process = Process.GetProcessById(pid);
        if (!GetProcessIoCounters(process.SafeHandle, out var io))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Reading process I/O failed for {role}.");
        }
        return new(role, pid, process.WorkingSet64, process.PrivateMemorySize64, process.TotalProcessorTime.TotalMilliseconds,
            io.ReadBytes, io.WriteBytes);
    }

    private sealed record ProcessReading(string Role, int Pid, long Working, long Private, double Cpu, ulong Read, ulong Write);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperations, WriteOperations, OtherOperations;
        internal ulong ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);

    [DllImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSize(string path, out uint high);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!sampler.HasExited) { sampler.Kill(); }
            await sampler.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await receive.WaitAsync(TimeSpan.FromSeconds(5));
            string messages = await stderr.WaitAsync(TimeSpan.FromSeconds(5));
            if (messages.Length != 0) { Console.Error.Write(messages); }
        }
        finally
        {
            sampler.Dispose();
            vmmem.Dispose();
            windows.Dispose();
            linux.Dispose();
            vm.Dispose();
        }
    }
}
