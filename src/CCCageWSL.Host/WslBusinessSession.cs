using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;

namespace CCCageWSL.Host;

internal sealed record WslManagementProbe(Guid InstanceId, ushort ControllerPort, ushort GatewayPort,
    ushort SubscriptionPort, string CredentialPath);

internal sealed record WslHostRouteProbe(IPEndPoint V4, IPEndPoint V6);

[SupportedOSPlatform("windows")]
internal sealed record WslJointShare(WslDirectoryFixture Directory, bool DisconnectShare);

internal sealed record WslJointFileChannel(Task Serve, Func<Task> Close);

[SupportedOSPlatform("windows")]
internal sealed record WslNetworkFaultProbe(EgressFault[] ExpectedFaults, Func<CancellationToken, Task>? Trigger = null,
    Func<CancellationToken, Task>? DuringVerification = null, bool HoldDns = true);

[SupportedOSPlatform("windows")]
internal sealed record WslEgressFixture(EgressPolicy Policy, BusinessDnsFixture Upstream, bool EnableDns, bool Recovery = false,
    EgressFault Inject = EgressFault.None, Func<CancellationToken, Task>? WaitForPendingDns = null,
    Func<CancellationToken, Task>? ChangeConfiguration = null, Action<EgressPolicy.Permit>? ObservePermit = null,
    ushort? ProtectedWindowsPort = null, bool CheckIsolation = false, Action? BeforePermit = null,
    WslManagementProbe? Management = null, WslNetworkFaultProbe? NetworkFault = null, Action<string>? ObserveResources = null,
    WslHostRouteProbe? HostRoute = null, WslJointShare? Joint = null);

[SupportedOSPlatform("windows")]
internal static class WslBusinessSession
{
    internal static readonly IPEndPoint FixtureTarget = new(IPAddress.Parse("23.45.67.89"), 18443);

    internal static async Task RunFixtureAsync(
        Process launcher, byte[] package, Guid resource, Guid registration, Guid generation, Guid challenge,
        MihomoGateway gateway, IPEndPoint echo, Action verifyOwnership, CancellationToken cancellation, WslEgressFixture fixture,
        WslJointFileChannel? fileChannel = null)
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
        var probeFailed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = ReadEvidenceAsync(launcher.StandardError, flowVerified, offlineVerified, relayExited, probeFailed, fixture.ObserveResources);
        Task launcherExit = launcher.WaitForExitAsync(token);
        bool inspectFault = fixture.NetworkFault is not null;
        bool inject = inspectFault || fixture.Inject != EgressFault.None;
        bool holdDns = inject && fixture.NetworkFault?.HoldDns != false;
        bool joint = fixture.Joint is not null;
        bool online = fixture.ProtectedWindowsPort.HasValue && !joint;
        bool resources = fixture.ObserveResources is not null;
        bool hostRoute = fixture.HostRoute is not null;
        int managementDenials = fixture.Management is null ? 0 : 6;
        int managementDns = fixture.Management is null ? 0 : 4;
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
                () => Volatile.Read(ref unknown) == 0
                    ? !relayExited.Task.IsCompleted && !launcher.HasExited && fileChannel?.Serve.IsCompleted != true
                    : null,
                token).WaitAsync(token);
            if (inject || online || resources || hostRoute)
            {
                Task offline = await Task.WhenAny(offlineVerified.Task, launcherExit, probeFailed.Task).WaitAsync(token);
                RejectProbeFailure(probeFailed.Task);
                if (offline != offlineVerified.Task)
                {
                    throw new IOException("The guarded launch ended before its offline check completed.");
                }
            }
            fixture.ObserveResources?.Invoke("P117_READY");
            fixture.BeforePermit?.Invoke();
            var verification = fixture.Policy.VerifyAsync(transport, gateway, gateway.Selected, gateway.ConfigurationVersion,
                new EgressDnsProbe("lease-check.p112.test", FixtureTarget.Address), fixture.Upstream, fixture.Recovery, token);
            if (fixture.NetworkFault?.DuringVerification is { } duringVerification)
            {
                await duringVerification(token);
            }
            permit = await verification;
            fixture.ObservePermit?.Invoke(permit);
            Console.WriteLine($"CHANNEL registration={registration:D} generation={generation:N} wslPid={launcherPid} "
                + $"corePid={gateway.Process.Id} node={gateway.SelectedName}");
            Console.WriteLine($"PERMIT online revision={gateway.ConfigurationVersion:N} recovery={fixture.Recovery}");
            fixture.ObserveResources?.Invoke($"P117_ONLINE {launcherPid} {gateway.Process.Id}");
            int fixtureMappings = 0;
            var channel = new BusinessChannel(gateway, target =>
                {
                    ++fixtureMappings;
                    return target.Equals(FixtureTarget) ? echo : null;
                },
                enableDns: fixture.EnableDns, dnsFixture: fixture.Upstream);
            var serve = channel.ServeAsync(fromLinux, toLinux, verifyOwnership, token, permit);
            Task revoked = Task.Delay(Timeout.InfiniteTimeSpan, permit.Token);
            var first = await Task.WhenAny(serve, flowVerified.Task, launcherExit, revoked, probeFailed.Task).WaitAsync(token);
            RejectProbeFailure(probeFailed.Task);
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

            if (holdDns)
            {
                await fixture.WaitForPendingDns!(token);
            }
            long faultAt = Stopwatch.GetTimestamp();
            if (fixture.NetworkFault?.Trigger is { } trigger)
            {
                await trigger(token);
            }
            switch (fixture.Inject)
            {
                case EgressFault.None when fixture.Joint is { DisconnectShare: true }:
                    await fileChannel!.Close().WaitAsync(token);
                    Console.WriteLine("P208_DISCONNECT file-reply=closed");
                    break;
                case EgressFault.None when inspectFault:
                    break;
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
            if (inspectFault)
            {
                Task faultEvent = await Task.WhenAny(revoked, probeFailed.Task, launcherExit).WaitAsync(TimeSpan.FromSeconds(15), token);
                if (faultEvent == probeFailed.Task
                    && HasLine(probeFailed.Task.Result, "P116_BYPASS held-tcp=echoed dns=servfail"))
                {
                    Console.WriteLine($"P116_HOST_DENIAL_FAILED elapsedMs={Stopwatch.GetElapsedTime(faultAt).TotalMilliseconds:F0} "
                        + $"state={fixture.Policy.Status.State} permitCancelled={permit.Token.IsCancellationRequested} "
                        + $"coreAlive={gateway.IsAvailable} opened={channel.Opened} dnsReplies={channel.DnsRequests} "
                        + $"toPeer={channel.ToPeer} fromPeer={channel.FromPeer}");
                }
                RejectProbeFailure(probeFailed.Task);
                if (faultEvent != revoked && !permit.Token.IsCancellationRequested)
                {
                    throw new IOException("The workload ended without an observed egress revocation.");
                }
            }
            try { await revoked.WaitAsync(token); }
            catch (OperationCanceledException) when (permit.Token.IsCancellationRequested) { }
            double revokedMs = Stopwatch.GetElapsedTime(faultAt).TotalMilliseconds;

            var expected = fixture.NetworkFault?.ExpectedFaults ?? [inject ? fixture.Inject : EgressFault.ChannelDisconnected];
            var status = fixture.Policy.Status;
            if (status.State != EgressState.Fault || !expected.Contains(status.Fault))
            {
                throw new IOException($"The host did not revoke the expected egress permission. Observed {status}.");
            }
            if (inspectFault)
            {
                Console.WriteLine("CASE independent WSL while the product egress is revoked");
                if (await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) != 0)
                {
                    throw new IOException("The independent WSL control failed after the product fault.");
                }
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
            int denied = joint ? 12 : (hostRoute ? 8 : inject || resources ? 0 : online || !fixture.EnableDns ? 6 : 9) + managementDenials;
            int dns = joint ? 8 : (hostRoute ? 4 : resources ? 10 : inspectFault ? 1 : fixture.EnableDns && !inject ? online ? 6 : 8 : 0) + managementDns;
            string fileResult = fixture.Joint?.DisconnectShare == true ? "file=closed" : "file=authorized";
            if (launcher.ExitCode != 0 || !HasLine(report, "P110_DISCONNECTED no-proxy=blocked")
                || !HasLine(report, $"READY {generation:N}") || channel.Opened != 1
                || channel.Denied != denied || channel.DnsRequests != dns
                || online && (channel.ProtectedTargetsDenied != 3 + managementDenials
                    || !HasLine(report, "P113_PROTECTED_DENIED direct=3 socks-ip=3 socks-name=3 dns=3"))
                || fixture.CheckIsolation && (!HasLine(report, "P114_WSL_CONFIG interop=off automount=off")
                    || !HasLine(report, "P114_INTEROP phase=offline workload=denied child=denied")
                    || !HasLine(report, "P114_INTEROP phase=online workload=denied child=denied")
                    || !HasLine(report, "P114_OFFLINE workload=pass child=pass")
                    || !HasLine(report, "P114_ONLINE workload=pass child=pass udp-associate=denied"))
                || !joint && fixture.Management is not null && (!HasLine(report, "P115_OFFLINE workload=pass child=pass direct-denials=6 file-denials=2")
                    || !HasLine(report, "P115_ONLINE workload=pass child=pass direct-denials=6 proxy-denials=6 file-denials=2 message-denials=12"))
                || joint && (channel.ProtectedTargetsDenied != denied || fixtureMappings != 1
                    || !HasLine(report, "P208_OFFLINE workload=pass child=pass shared=read-write")
                    || !HasLine(report, "P208_ONLINE workload=pass child=pass management=denied shared=live")
                    || !HasLine(report, $"P208_FAULT workload=pass child=pass tcp=closed dns=closed {fileResult}"))
                || hostRoute && (channel.ProtectedTargetsDenied != 4 || fixtureMappings != 1
                    || !HasLine(report, "P118_DENIED workload=pass child=pass family=ipv4,ipv6 direct=4 socks-ip=4 socks-name=4 dns=4"))
                || fixture.EnableDns && !HasLine(report, "P111_DNS_OFFLINE no-resolver=reachable")
                || inspectFault && (!HasLine(report, "P116_PARENT_DNS selected-answer=verified")
                    || !HasLine(report, "P116_DENIED workload=pass child=pass"))
                || holdDns && !HasLine(report, "P112_INFLIGHT_DISCARDED")
                || !holdDns && inspectFault && !HasLine(report, "P116_IDLE_DNS workload-query=absent")
                || channel.ToPeer != (resources ? 1179648 : 131072) || channel.FromPeer != channel.ToPeer + 8)
            {
                throw new IOException($"The bound business flow or disconnection evidence was incomplete "
                    + $"(opened={channel.Opened}, denied={channel.Denied}, dns={channel.DnsRequests}).");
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
            if (joint)
            {
                Console.WriteLine($"P208_GATEWAY protected-denied={channel.ProtectedTargetsDenied} mappings={fixtureMappings}");
            }
            if (hostRoute)
            {
                Console.WriteLine($"P118_GATEWAY ipDeniedBeforeMapping={channel.ProtectedTargetsDenied} totalDenied={channel.Denied} "
                    + $"dnsReplies={channel.DnsRequests} fixtureMappings={fixtureMappings} businessOpened={channel.Opened}");
            }
            if (inject)
            {
                Console.WriteLine($"PASS permit revoked fault={status.Fault} revokedMs={revokedMs:F0} guestMs={Stopwatch.GetElapsedTime(faultAt).TotalMilliseconds:F0}");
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

    internal static async Task PulseAsync(EgressPolicy policy, CancellationToken cancellation)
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
        TaskCompletionSource offlineVerified, TaskCompletionSource relayExited, TaskCompletionSource<string> probeFailed,
        Action<string>? observeResources)
    {
        var report = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (report.Length + line.Length > 32 * 1024)
            {
                throw new InvalidDataException("The fixed Linux launcher exceeded its diagnostic budget.");
            }
            report.AppendLine(line);
            if (line.StartsWith("P117_", StringComparison.Ordinal))
            {
                observeResources?.Invoke(line);
            }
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
            if (line.StartsWith("P114_ABORT ", StringComparison.Ordinal) || line.StartsWith("P115_ABORT ", StringComparison.Ordinal)
                || line.StartsWith("P116_ABORT ", StringComparison.Ordinal) || line.StartsWith("P116_BYPASS ", StringComparison.Ordinal)
                || line.StartsWith("P118_ABORT ", StringComparison.Ordinal) || line.StartsWith("P118_BYPASS ", StringComparison.Ordinal)
                || line.StartsWith("P208_SCOPE_FAILURE ", StringComparison.Ordinal) || line.StartsWith("P208_ABORT ", StringComparison.Ordinal))
            {
                probeFailed.TrySetResult(report.ToString());
            }
        }
        return report.ToString();
    }

    private static void RejectProbeFailure(Task<string> failure)
    {
        if (failure.IsCompletedSuccessfully)
        {
            throw new IOException(failure.Result);
        }
    }

    private static bool HasLine(string text, string line) =>
        text.Split('\n').Any(value => value.TrimEnd('\r') == line);
}
