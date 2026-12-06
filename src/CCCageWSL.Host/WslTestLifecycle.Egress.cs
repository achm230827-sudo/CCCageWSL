using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Security;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    private static string ReadWorkbenchAttachment(string script) =>
        ReadScript("P305.workbench-attach.sh") + "\n" + ReadScript(script);

    internal async Task<(WorkbenchRelay Relay, EgressTransport Transport)> AttachWorkbenchEgressAsync(
        WorkbenchRun run, CancellationToken cancellation)
    {
        if (!run.IsAlive || !HasGeneration(run.Generation) || !await IsVerifiedRunningAsync())
        {
            throw new SecurityException("The egress relay requires its verified product generation.");
        }
        using var archive = new MemoryStream();
        string digest;
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            digest = WriteExecutable(writer, Path.Combine(repository, ".artifacts", "P1-10", "relay"), "relay");
        }

        cancellation.ThrowIfCancellationRequested();
        var challenge = Guid.NewGuid();
        var process = WslHost.StartGuard(name, ReadWorkbenchAttachment("P305.egress.sh"),
            resourceId.ToString("D"), run.Generation.ToString("N"), challenge.ToString("N"),
            archive.Length.ToString(CultureInfo.InvariantCulture), digest);
        var relay = new WorkbenchRelay(process);
        try
        {
            await relay.Output.WriteAsync(archive.GetBuffer().AsMemory(0, (int)archive.Length), cancellation);
            await relay.Output.FlushAsync(cancellation);
            var transport = await EgressTransport.AttachAsync(resourceId, registrationId, run.Generation, challenge,
                relay.Input, relay.Output, VerifyLaunch, () => relay.IsAlive && run.IsAlive, cancellation);
            return (relay, transport);
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }

        void VerifyLaunch()
        {
            verifyOwnership();
            if (!run.IsAlive || !HasGeneration(run.Generation))
            {
                throw new SecurityException("The relay no longer belongs to the verified product generation.");
            }
        }
    }

    internal sealed class WorkbenchRelay : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Task diagnostics;
        private readonly TaskCompletionSource<bool> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool exited;

        internal WorkbenchRelay(Process process)
        {
            this.process = process;
            Input = process.StandardOutput.BaseStream;
            Output = process.StandardInput.BaseStream;
            diagnostics = ObserveAsync();
        }

        internal Stream Input { get; }
        internal Stream Output { get; }
        internal Task<bool> Listening => listening.Task;
        internal bool IsAlive => !exited && !process.HasExited;

        private async Task ObserveAsync()
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    if (line == "P305_RELAY_READY") listening.TrySetResult(true);
                    if (line == "P112_RELAY_EXITED") exited = true;
                }
            }
            finally
            {
                exited = true;
                listening.TrySetResult(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                await Output.DisposeAsync();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(7)); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    throw;
                }
                finally { await Input.DisposeAsync(); }
                await diagnostics;
            }
        }
    }
}
