using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal sealed record BrowserTestProfile(Guid Key, string CertificatePem, bool UseProxy = true, bool ClaudeFixture = false);

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchBrowser
{
    private readonly CancellationTokenSource stop = new();
    internal BrowserOffer Offer { get; }
    internal Task Completion { get; }

    internal WorkbenchBrowser(ManagementIdentity owner, Guid instance, WslTestLifecycle.WorkbenchRun run, BrowserTestProfile? fixture)
    {
        string name = $"{BrowserProtocol.PipePrefix}{Guid.NewGuid():N}";
        Guid ticket = Guid.NewGuid();
        var pipe = ManagementChannel.CreatePipe(name, owner.LogonSid, PipeTransmissionMode.Byte, 16384);
        Offer = new(instance, BrowserAdmission.Accepted, name, ticket);
        Completion = ServeAsync(pipe, owner, ticket, run, fixture);
    }

    internal void Cancel()
    {
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, ManagementIdentity owner, Guid ticket,
        WslTestLifecycle.WorkbenchRun run, BrowserTestProfile? fixture)
    {
        using (pipe)
        using (stop)
        {
            var cancellation = stop.Token;
            try
            {
                using (var attach = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    attach.CancelAfter(TimeSpan.FromSeconds(6));
                    await pipe.WaitForConnectionAsync(attach.Token);
                    var hello = new byte[16];
                    await pipe.ReadExactlyAsync(hello, attach.Token);
                    if (!owner.MatchesClient(pipe) || new Guid(hello) != ticket)
                    {
                        throw new SecurityException("The browser viewer was not authorized.");
                    }
                }

                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                startup.CancelAfter(TimeSpan.FromSeconds(32));
                await using var relay = await WslTestDistribution.WithWorkbenchLifecycleAsync(
                    lifecycle => lifecycle.StartBrowserAsync(run, ticket, startup.Token, fixture));
                using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                var upload = pipe.CopyToAsync(relay.Input, 16384, serving.Token);
                var download = relay.Output.CopyToAsync(pipe, 16384, serving.Token);
                var guardExit = run.Guard.WaitForExitAsync(serving.Token);
                try { await await Task.WhenAny(upload, download, guardExit, run.Share?.Completion ?? guardExit); }
                finally
                {
                    await serving.CancelAsync();
                    pipe.Close();
                    await relay.Input.DisposeAsync();
                    await relay.Output.DisposeAsync();
                    try { await Task.WhenAll(upload, download, guardExit).WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (Exception) when (serving.IsCancellationRequested) { }
                }
            }
            catch (Exception error)
            {
                if (!cancellation.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Workbench browser closed ({error.GetType().Name}).");
                }
            }
        }
    }
}
