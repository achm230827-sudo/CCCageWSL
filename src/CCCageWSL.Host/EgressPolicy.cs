using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security;

namespace CCCageWSL.Host;

internal enum EgressState { Offline, Verifying, Online, Fault, Recovering, ConfigurationFailed }
internal enum EgressFault { None, ConfigurationChanged, CoreExited, ChannelDisconnected, ControlLost, Unknown, VerificationFailed, DnsUnavailable, BusinessUnavailable }
internal readonly record struct EgressStatus(EgressState State, EgressFault Fault);
internal sealed record EgressDnsProbe(string Name, IPAddress Expected, IPAddress? Alternate = null);

[SupportedOSPlatform("windows")]
internal sealed class EgressTransport
{
    private readonly Func<bool?> observe;
    private readonly object closeGate = new();
    private Task? closedOutput;
    private int claimed;
    internal Guid Registration { get; }
    internal Guid Generation { get; }
    internal Stream Input { get; }
    internal Stream Output { get; }
    internal Action VerifyOwnership { get; }
    internal bool? IsLive => observe();

    internal Task CloseOutputAsync()
    {
        lock (closeGate)
        {
            return closedOutput ??= Output.DisposeAsync().AsTask();
        }
    }

    internal void Claim()
    {
        if (Interlocked.Exchange(ref claimed, 1) != 0)
        {
            throw new SecurityException("A previously claimed launch cannot be reused for another verification.");
        }
    }

    private EgressTransport(Guid registration, Guid generation, Stream input, Stream output,
        Action verifyOwnership, Func<bool?> observe)
    {
        Registration = registration;
        Generation = generation;
        Input = input;
        Output = output;
        VerifyOwnership = verifyOwnership;
        this.observe = observe;
    }

    internal static async Task<EgressTransport> AttachAsync(Guid resource, Guid registration, Guid generation, Guid challenge,
        Stream input, Stream output, Action verifyOwnership, Func<bool?> observe, CancellationToken cancellation)
    {
        if (resource == Guid.Empty || registration == Guid.Empty || generation == Guid.Empty || challenge == Guid.Empty
            || !input.CanRead || !output.CanWrite || ReferenceEquals(input, output))
        {
            throw new SecurityException("An owned launch and two verified standard streams are required.");
        }
        await BusinessChannel.VerifyGreetingAsync(input, resource, generation, challenge, cancellation);
        verifyOwnership();
        if (observe() != true)
        {
            throw new SecurityException("The owned launcher is not available.");
        }
        return new EgressTransport(registration, generation, input, output, verifyOwnership, observe);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class EgressPolicy : IDisposable
{
    internal static readonly TimeSpan Lease = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DnsHealthInterval = TimeSpan.FromSeconds(3);
    private readonly object gate = new();
    private readonly ManagementIdentity owner = ManagementIdentity.ReadCurrentHost();
    private readonly Timer watchdog;
    private readonly Action<EgressFault>? captureFault;
    private EgressStatus status = new(EgressState.Offline, EgressFault.None);
    private Guid registration;
    private long? lastPulse;
    private ProxyNode? selected;
    private Permit? current;
    private bool disposed;

    internal EgressPolicy(Action<EgressFault>? captureFault = null)
    {
        this.captureFault = captureFault;
        watchdog = new Timer(_ => Inspect(), null, 50, 50);
    }

    internal EgressStatus Status
    {
        get
        {
            lock (gate)
            {
                InspectLocked();
                return status;
            }
        }
    }

    internal void Pulse()
    {
        RequireOwner();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // A late heartbeat must not repair an expired authorization.
            InspectLocked();
            lastPulse = Stopwatch.GetTimestamp();
        }
    }

    internal async Task<Permit> VerifyAsync(EgressTransport transport, MihomoGateway gateway, ProxyNode manual,
        Guid configurationVersion, EgressDnsProbe probe, BusinessDnsFixture? fixture, bool recovery, CancellationToken cancellation,
        Func<BusinessDns, CancellationToken, Task>? verifyBusiness = null)
    {
        RequireOwner();
        Permit attempt;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            InspectLocked();
            if (recovery && (status.State != EgressState.Fault || !ReferenceEquals(selected, manual)))
            {
                throw new SecurityException("Recovery requires the original manual selection and an explicit fault recovery.");
            }
            if (registration != Guid.Empty && registration != transport.Registration)
            {
                throw new SecurityException("The transport belongs to another registered instance.");
            }
            RetireLocked(recovery ? EgressState.Recovering : EgressState.Verifying, EgressFault.None);
            registration = transport.Registration;
            selected = manual;
            if (!ReferenceEquals(gateway.Selected, manual) || configurationVersion == Guid.Empty
                || gateway.ConfigurationVersion != configurationVersion)
            {
                RetireLocked(EgressState.ConfigurationFailed, EgressFault.ConfigurationChanged);
                throw new SecurityException("The loaded configuration does not match the authorized node and revision.");
            }
            try { transport.Claim(); }
            catch (SecurityException)
            {
                RetireLocked(EgressState.Fault, EgressFault.Unknown);
                throw;
            }
            attempt = new Permit(this, transport, gateway);
            current = attempt;
            InspectLocked();
        }

        using var verify = CancellationTokenSource.CreateLinkedTokenSource(cancellation, attempt.Token);
        var failedCheck = EgressFault.VerificationFailed;
        try
        {
            attempt.VerifyInstance();
            var dns = new BusinessDns(gateway, new BootstrapAddressPolicy(WindowsBootstrapRoutes.ReadProtected), fixture);
            if (verifyBusiness is not null) failedCheck = EgressFault.DnsUnavailable;
            await dns.VerifyAsync(probe, verify.Token);
            if (verifyBusiness is not null)
            {
                failedCheck = EgressFault.BusinessUnavailable;
                await verifyBusiness(dns, verify.Token);
                failedCheck = EgressFault.VerificationFailed;
            }
            attempt.VerifyInstance();
            lock (gate)
            {
                verify.Token.ThrowIfCancellationRequested();
                InspectLocked();
                if (current != attempt)
                {
                    throw new IOException("The authorization changed during verification.");
                }
                status = new(EgressState.Online, EgressFault.None);
                _ = MonitorDnsAsync(attempt, dns, probe);
                return attempt;
            }
        }
        catch
        {
            Fail(attempt, failedCheck);
            throw;
        }
    }

    private static async Task MonitorDnsAsync(Permit permit, BusinessDns dns, EgressDnsProbe probe)
    {
        try
        {
            using var timer = new PeriodicTimer(DnsHealthInterval);
            while (await timer.WaitForNextTickAsync(permit.Token))
            {
                await dns.VerifyAsync(probe, permit.Token);
            }
        }
        catch (OperationCanceledException) when (permit.Token.IsCancellationRequested) { }
        catch (Exception) { permit.Fail(EgressFault.DnsUnavailable); }
    }

    internal void Disconnect()
    {
        RequireOwner();
        lock (gate) { RetireLocked(EgressState.Offline, EgressFault.None); }
    }

    internal void ConfigurationFailed()
    {
        RequireOwner();
        lock (gate) { RetireLocked(EgressState.ConfigurationFailed, EgressFault.ConfigurationChanged); }
    }

    private void Inspect()
    {
        lock (gate) { InspectLocked(); }
    }

    private void InspectLocked()
    {
        if (current is not { } attempt)
        {
            return;
        }
        EgressFault fault;
        try
        {
            fault = attempt.Gateway.IsRetired ? EgressFault.ConfigurationChanged
                : !attempt.Gateway.IsAvailable ? EgressFault.CoreExited
                : lastPulse is not long timestamp || Stopwatch.GetElapsedTime(timestamp) >= Lease ? EgressFault.ControlLost
                : attempt.Transport.IsLive switch
                {
                    true => EgressFault.None,
                    false => EgressFault.ChannelDisconnected,
                    null => EgressFault.Unknown
                };
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            fault = EgressFault.Unknown;
        }
        if (fault != EgressFault.None)
        {
            RetireLocked(EgressState.Fault, fault);
        }
    }

    private void Fail(Permit expected, EgressFault reason)
    {
        lock (gate)
        {
            InspectLocked();
            if (current == expected)
            {
                RetireLocked(EgressState.Fault, reason);
            }
        }
    }

    private void RetireLocked(EgressState next, EgressFault fault)
    {
        var previous = current;
        current = null;
        status = new(next, fault);
        // Mark the token cancelled immediately. Run socket and I/O callbacks outside the state lock.
        previous?.Cancel();
        if (fault != EgressFault.None) captureFault?.Invoke(fault);
    }

    private void RequireOwner()
    {
        if (ManagementIdentity.ReadCurrentHost() != owner)
        {
            throw new SecurityException("Egress control belongs to the originating Windows logon.");
        }
    }

    public void Dispose()
    {
        RequireOwner();
        lock (gate)
        {
            disposed = true;
            RetireLocked(EgressState.Offline, EgressFault.None);
            watchdog.Dispose();
        }
    }

    internal sealed class Permit(EgressPolicy policy, EgressTransport transport, MihomoGateway gateway)
    {
        private readonly CancellationTokenSource revoked = new();
        internal EgressTransport Transport { get; } = transport;
        internal MihomoGateway Gateway { get; } = gateway;
        internal CancellationToken Token => revoked.Token;

        internal void RequireOnline(EgressTransport transport, MihomoGateway gateway)
        {
            lock (policy.gate)
            {
                policy.InspectLocked();
                if (policy.current != this || policy.status.State != EgressState.Online
                    || !ReferenceEquals(Transport, transport) || !ReferenceEquals(Gateway, gateway))
                {
                    throw new OperationCanceledException("No active egress permission for this channel and core.", Token);
                }
            }
        }

        internal void VerifyInstance()
        {
            Token.ThrowIfCancellationRequested();
            try { Transport.VerifyOwnership(); }
            catch
            {
                Fail(EgressFault.Unknown);
                throw;
            }
        }

        internal void Fail(EgressFault reason) => policy.Fail(this, reason);
        internal void Cancel()
        {
            _ = revoked.CancelAsync();
            // Retire the owned pipe independently of guest reads and the controller's progress.
            _ = Task.Run(Transport.CloseOutputAsync);
        }
    }
}
