using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed record WslEgressFixture(EgressPolicy Policy, BusinessDnsFixture Upstream, bool EnableDns, bool Recovery = false,
    EgressFault Inject = EgressFault.None, Func<CancellationToken, Task>? WaitForPendingDns = null,
    Func<CancellationToken, Task>? ChangeConfiguration = null, Action<EgressPolicy.Permit>? ObservePermit = null,
    ushort? ProtectedWindowsPort = null);

[SupportedOSPlatform("windows")]
internal static class WslBusinessSession
{
    internal static readonly IPEndPoint FixtureTarget = new(IPAddress.Parse("23.45.67.89"), 18443);

    internal static async Task RunFixtureAsync(
        Process launcher, byte[] package, Guid resource, Guid registration, Guid generation, Guid challenge,
        MihomoGateway gateway, IPEndPoint echo, Action verifyOwnership, CancellationToken cancellation, WslEgressFixture fixture)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        int launcherPid = launcher.Id;
        var fromLinux = launcher.StandardOutput.BaseStream;
        var toLinux = launcher.StandardInput.BaseStream;
        var flowVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offlineVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relayExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = ReadEvidenceAsync(launcher.StandardError, flowVerified, offlineVerified, relayExited);
        Task launcherExit = launcher.WaitForExitAsync(token);
        bool inject = fixture.Inject != EgressFault.None;
        bool online = fixture.ProtectedWindowsPort.HasValue;
        int unknown = 0;
        using var controller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task heartbeats = PulseAsync(fixture.Policy, controller.Token);
        EgressPolicy.Permit? permit = null;
        try
        {
            await toLinux.WriteAsync(package, token).AsTask().WaitAsync(token);
            await toLinux.FlushAsync(token).WaitAsync(token);
            var transport = await EgressTransport.AttachAsync(resource, registration, generation, challenge, fromLinux,
                toLinux, verifyOwnership,
                () => Volatile.Read(ref unknown) == 0 ? !relayExited.Task.IsCompleted && !launcher.HasExited : null,
                token).WaitAsync(token);
            if (inject || online)
            {
                await offlineVerified.Task.WaitAsync(token);
            }
            permit = await fixture.Policy.VerifyAsync(transport, gateway, gateway.Selected, gateway.ConfigurationVersion,
                new EgressDnsProbe("lease-check.p112.test", FixtureTarget.Address), fixture.Upstream, fixture.Recovery, token);
            fixture.ObservePermit?.Invoke(permit);
            Console.WriteLine($"CHANNEL registration={registration:D} generation={generation:N} wslPid={launcherPid} "
                + $"corePid={gateway.Process.Id} node={gateway.SelectedName}");
            Console.WriteLine($"PERMIT online revision={gateway.ConfigurationVersion:N} recovery={fixture.Recovery}");
            var channel = new BusinessChannel(gateway, target => target.Equals(FixtureTarget) ? echo : null,
                enableDns: fixture.EnableDns, dnsFixture: fixture.Upstream);
            var serve = channel.ServeAsync(fromLinux, toLinux, verifyOwnership, token, permit);
            Task revoked = Task.Delay(Timeout.InfiniteTimeSpan, permit.Token);
            var first = await Task.WhenAny(serve, flowVerified.Task, launcherExit, revoked).WaitAsync(token);
            if (first == serve)
            {
                await serve;
            }
            if (first != flowVerified.Task || launcher.HasExited || !gateway.IsAvailable)
            {
                throw new IOException("The owned channel closed before the live workload verified the flow.");
            }
            Console.WriteLine("CASE independent control while the product flow is held");
            if (await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) != 0)
            {
                throw new IOException("The independent WSL control no longer completed its connection and DNS checks.");
            }

            if (inject)
            {
                await fixture.WaitForPendingDns!(token);
            }
            long faultAt = Stopwatch.GetTimestamp();
            switch (fixture.Inject)
            {
                case EgressFault.ConfigurationChanged:
                    await fixture.ChangeConfiguration!(token);
                    break;
                case EgressFault.CoreExited:
                    gateway.Process.StopOwnedJob();
                    break;
                case EgressFault.ControlLost:
                    await controller.CancelAsync();
                    await heartbeats;
                    break;
                case EgressFault.Unknown:
                    Volatile.Write(ref unknown, 1);
                    break;
                default:
                    // Closing this launch's input lets the Linux relay report EOF of the distinct reverse stream.
                    await transport.CloseOutputAsync().WaitAsync(token);
                    break;
            }
            try { await revoked.WaitAsync(token); }
            catch (OperationCanceledException) when (permit.Token.IsCancellationRequested) { }
            double revokedMs = Stopwatch.GetElapsedTime(faultAt).TotalMilliseconds;

            var expected = inject ? fixture.Inject : EgressFault.ChannelDisconnected;
            if (fixture.Policy.Status != new EgressStatus(EgressState.Fault, expected))
            {
                throw new IOException("The host did not revoke the expected egress permission.");
            }
            await transport.CloseOutputAsync().WaitAsync(token);
            try
            {
                await serve.WaitAsync(token);
                throw new IOException("The transport completed without closing the held business flow.");
            }
            catch (EndOfStreamException) { }
            catch (OperationCanceledException) when (permit.Token.IsCancellationRequested) { }
            catch (IOException) when (permit.Token.IsCancellationRequested && serve.IsFaulted) { }
            catch (ObjectDisposedException) when (permit.Token.IsCancellationRequested) { }

            await launcherExit;
            string report = await diagnostics.WaitAsync(token);
            Console.Write(report);
            verifyOwnership();
            if (launcher.ExitCode != 0 || !HasLine(report, "P110_DISCONNECTED no-proxy=blocked")
                || !HasLine(report, $"READY {generation:N}") || channel.Opened != 1
                || channel.Denied != (inject ? 0 : online || !fixture.EnableDns ? 6 : 9)
                || channel.DnsRequests != (fixture.EnableDns && !inject ? online ? 6 : 8 : 0)
                || online && (channel.ProtectedTargetsDenied != 3
                    || !HasLine(report, "P113_PROTECTED_DENIED direct=3 socks-ip=3 socks-name=3 dns=3"))
                || fixture.EnableDns && !HasLine(report, "P111_DNS_OFFLINE no-resolver=reachable")
                || inject && !HasLine(report, "P112_INFLIGHT_DISCARDED")
                || channel.ToPeer != 131072 || channel.FromPeer != 131080)
            {
                throw new IOException("The bound business flow or disconnection evidence was incomplete.");
            }
            Console.WriteLine($"PASS gateway opened={channel.Opened} denied={channel.Denied} "
                + $"toPeer={channel.ToPeer} fromPeer={channel.FromPeer}");
            if (fixture.EnableDns)
            {
                Console.WriteLine($"PASS business DNS replies={channel.DnsRequests}");
            }
            if (online)
            {
                Console.WriteLine($"PASS gateway address policy denied {channel.ProtectedTargetsDenied} live IP requests before fixture mapping");
            }
            if (inject)
            {
                Console.WriteLine($"PASS permit revoked fault={expected} revokedMs={revokedMs:F0} guestMs={Stopwatch.GetElapsedTime(faultAt).TotalMilliseconds:F0}");
            }
        }
        catch
        {
            if (launcher.HasExited)
            {
                Console.Error.Write(await diagnostics.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            throw;
        }
        finally
        {
            permit?.Fail(EgressFault.ChannelDisconnected);
            await deadline.CancelAsync();
            await heartbeats;
            if (!launcher.HasExited)
            {
                launcher.Kill();
                await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static async Task PulseAsync(EgressPolicy policy, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            policy.Pulse();
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                policy.Pulse();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static async Task<string> ReadEvidenceAsync(StreamReader reader, TaskCompletionSource flowVerified,
        TaskCompletionSource offlineVerified, TaskCompletionSource relayExited)
    {
        var report = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (report.Length + line.Length > 32 * 1024)
            {
                throw new InvalidDataException("The fixed Linux launcher exceeded its diagnostic budget.");
            }
            report.AppendLine(line);
            if (line == "P110_FLOW_VERIFIED")
            {
                flowVerified.TrySetResult();
            }
            if (line == "P112_DEFAULT_DENIED")
            {
                offlineVerified.TrySetResult();
            }
            if (line == "P112_RELAY_EXITED")
            {
                relayExited.TrySetResult();
            }
        }
        return report.ToString();
    }

    private static bool HasLine(string text, string line) =>
        text.Split('\n').Any(value => value.TrimEnd('\r') == line);
}
