using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Security;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    internal WorkbenchProjectStore Projects() => new(Path.Combine(runtime, "workbench-projects"), resourceId, registrationId);

    private async Task<WorkbenchShare> StartWorkbenchShareAsync(Guid generation, DirectoryGrants grants, Guid main,
        CancellationToken cancellation)
    {
        using var archive = new MemoryStream();
        string digest;
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            digest = WriteExecutable(writer, Path.Combine(repository, ".artifacts", "P2-03", "sharefs"), "sharefs");
        }
        var ticket = Guid.NewGuid();
        var backend = WslHost.StartGuard(name, ReadWorkbenchAttachment("P306.share.sh"), resourceId.ToString("D"),
            generation.ToString("N"), ticket.ToString("N"), archive.Length.ToString(CultureInfo.InvariantCulture), digest);
        var share = new WorkbenchShare(backend, grants, resourceId, generation, ticket, main, VerifyLaunch, archive.ToArray(),
            cancellation);
        try
        {
            if (!await share.Ready.WaitAsync(cancellation) || !share.IsAlive)
            {
                throw new WorkbenchProjectException("The Windows share did not verify its private file channel.");
            }
            return share;
        }
        catch
        {
            await share.DisposeAsync();
            throw;
        }

        void VerifyLaunch()
        {
            verifyOwnership();
            if (!HasGeneration(generation))
            {
                throw new SecurityException("The file channel no longer belongs to the current product generation.");
            }
        }
    }

    internal sealed class WorkbenchShare : IAsyncDisposable
    {
        private readonly Process backend;
        private readonly CancellationTokenSource stop = new();
        private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task service;
        private readonly Task diagnostics;

        internal WorkbenchShare(Process backend, DirectoryGrants grants, Guid resource, Guid generation, Guid ticket, Guid main,
            Action verifyLaunch, byte[] archive, CancellationToken startup)
        {
            this.backend = backend;
            Grants = grants;
            Ticket = ticket;
            diagnostics = DrainAsync(backend.StandardError);
            service = RunAsync(resource, generation, main, verifyLaunch, archive, startup);
        }

        internal DirectoryGrants Grants { get; }
        internal Guid Ticket { get; }
        internal Task<bool> Ready => ready.Task;
        internal Task Completion => service;
        internal bool IsAlive => !service.IsCompleted && !backend.HasExited;

        private async Task RunAsync(Guid resource, Guid generation, Guid main, Action verifyLaunch, byte[] archive,
            CancellationToken startup)
        {
            var output = backend.StandardInput.BaseStream;
            try
            {
                await output.WriteAsync(archive, startup);
                await output.FlushAsync(startup);
                await WslDirectorySession.ServeWorkbenchAsync(backend, resource, generation, Ticket, main,
                    verifyLaunch, Grants, ready, stop.Token);
            }
            catch (Exception error)
            {
                if (!stop.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Workbench file channel closed ({error.GetType().Name}).");
                }
            }
            finally
            {
                ready.TrySetResult(false);
                await output.DisposeAsync();
            }
        }

        private static async Task DrainAsync(StreamReader errors)
        {
            while (await errors.ReadLineAsync() is { } line)
            {
                if (line == "P203_BACKEND uid=20002 gid=20002 noNewPrivs=1 nonTTY=1") Console.WriteLine(line);
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (backend)
            using (stop)
            {
                stop.Cancel();
                await backend.StandardInput.BaseStream.DisposeAsync();
                try
                {
                    await backend.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(7));
                }
                catch (TimeoutException)
                {
                    if (!backend.HasExited) backend.Kill();
                    await backend.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally
                {
                    await backend.StandardOutput.BaseStream.DisposeAsync();
                    await Task.WhenAll(service, diagnostics).WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }
}
