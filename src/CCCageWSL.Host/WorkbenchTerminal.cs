using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Threading.Channels;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchTerminal(WslTestLifecycle.WorkbenchRun run, bool includeProxyProbe,
    bool includePreviewProbe, Guid? claudeFixture) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Guid scope = Guid.NewGuid();
    private readonly TerminalHistory history = new();
    private readonly Channel<TerminalFrame> commands = Channel.CreateBounded<TerminalFrame>(
        new BoundedChannelOptions(16) { SingleReader = true });
    private Task? attachment;
    private Task? session;
    private bool viewerReady;
    private bool ended;
    private byte? exitCode;

    internal TerminalOffer Open(ManagementIdentity owner, Guid instance)
    {
        lock (gate)
        {
            if (stop.IsCancellationRequested || !run.IsAlive)
            {
                return new(instance, TerminalAdmission.Unavailable, null, Guid.Empty);
            }
            if (ended || attachment is { IsCompleted: false })
            {
                return new(instance, TerminalAdmission.Busy, null, Guid.Empty);
            }
            string name = $"{TerminalProtocol.PipePrefix}{Guid.NewGuid():N}";
            var ticket = Guid.NewGuid();
            var pipe = ManagementChannel.CreatePipe(name, owner.LogonSid, PipeTransmissionMode.Byte, TerminalProtocol.MaxPayload);
            attachment = Task.Run(() => ServeAttachmentAsync(pipe, owner, ticket));
            return new(instance, TerminalAdmission.Accepted, name, ticket);
        }
    }

    internal TerminalSessionStatus? ReadStatus()
    {
        lock (gate)
        {
            if (ended)
                return exitCode is { } code ? new(TerminalSessionState.Exited, code) : new(TerminalSessionState.Failed);
            if (viewerReady)
                return new(TerminalSessionState.Attached);
            if (attachment is { IsCompleted: false })
                return new(TerminalSessionState.Connecting);
            return session is null ? null : new(TerminalSessionState.Detached);
        }
    }

    internal bool ReleaseIfFinished()
    {
        lock (gate)
        {
            if (session is not { IsCompleted: true } || attachment is { IsCompleted: false }) return false;
            history.Clear();
            stop.Dispose();
            return true;
        }
    }

    internal void Cancel() => stop.Cancel();

    public async ValueTask DisposeAsync()
    {
        Cancel();
        if (attachment is { } connecting) await connecting;
        if (session is { } running) await running;
        history.Clear();
        stop.Dispose();
    }

    private async Task ServeAttachmentAsync(NamedPipeServerStream pipe, ManagementIdentity owner, Guid ticket)
    {
        var cancellation = stop.Token;
        using (pipe)
        {
            try
            {
                var first = await AttachAsync(pipe, owner, ticket, cancellation);
                if (!run.IsAlive) throw new SecurityException("The active product guard has exited.");

                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                startup.CancelAfter(TimeSpan.FromSeconds(20));
                if (session is null)
                {
                    var relay = await WslTestDistribution.WithWorkbenchLifecycleAsync(lifecycle =>
                        lifecycle.StartTerminalAsync(run, scope, first, startup.Token, includeProxyProbe, includePreviewProbe, claudeFixture));
                    lock (gate) session = Task.Run(() => RunSessionAsync(relay));
                }
                else
                {
                    bool sameGeneration = await WslTestDistribution.WithWorkbenchLifecycleAsync(lifecycle =>
                        Task.FromResult(run.IsAlive && lifecycle.HasGeneration(run.Generation)));
                    if (!sameGeneration)
                    {
                        Cancel();
                        throw new SecurityException("The terminal session is no longer in the verified product generation.");
                    }
                    if (!commands.Writer.TryWrite(first))
                        throw new IOException("The terminal session could not accept the viewer size.");
                }

                await TerminalProtocol.WriteAsync(pipe, TerminalFrameKind.Ready, ReadOnlyMemory<byte>.Empty, startup.Token);
                lock (gate) viewerReady = true;
                await RelayAttachmentAsync(pipe, cancellation);
            }
            catch (Exception error)
            {
                if (!cancellation.IsCancellationRequested && error is not EndOfStreamException)
                    Console.Error.WriteLine($"Workbench terminal attachment closed ({error.GetType().Name}).");
            }
            finally
            {
                lock (gate) viewerReady = false;
            }
        }
    }

    private static async Task<TerminalFrame> AttachAsync(NamedPipeServerStream pipe, ManagementIdentity owner, Guid ticket,
        CancellationToken cancellation)
    {
        using var attach = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attach.CancelAfter(TimeSpan.FromSeconds(6));
        await pipe.WaitForConnectionAsync(attach.Token);
        var hello = new byte[16];
        await pipe.ReadExactlyAsync(hello, attach.Token);
        if (!owner.MatchesClient(pipe) || new Guid(hello) != ticket)
        {
            throw new SecurityException("The terminal attachment was not authorized.");
        }
        var first = await TerminalProtocol.ReadAsync(pipe, attach.Token);
        return first is { Kind: TerminalFrameKind.Resize } ? first
            : throw new InvalidDataException("The terminal did not send its initial size.");
    }

    private async Task RelayAttachmentAsync(NamedPipeServerStream pipe, CancellationToken cancellation)
    {
        using var viewing = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var input = ReadViewerAsync(pipe, viewing.Token);
        var output = WriteViewerAsync(pipe, viewing.Token);
        try { await await Task.WhenAny(input, output); }
        finally
        {
            viewing.Cancel();
            pipe.Close();
            try { await Task.WhenAll(input, output); }
            catch (Exception) when (viewing.IsCancellationRequested) { }
        }
    }

    private async Task ReadViewerAsync(Stream pipe, CancellationToken cancellation)
    {
        while (await TerminalProtocol.ReadAsync(pipe, cancellation) is { } frame)
        {
            if (frame.Kind is not (TerminalFrameKind.Input or TerminalFrameKind.Resize))
                throw new InvalidDataException("A terminal frame arrived in an invalid direction.");
            if (!commands.Writer.TryWrite(frame))
                throw new IOException("The terminal input queue is unavailable.");
        }
    }

    private async Task WriteViewerAsync(Stream pipe, CancellationToken cancellation)
    {
        history.AttachViewer();
        try
        {
            while (await history.ReadAsync(cancellation) is { } data)
            {
                for (int offset = 0; offset < data.Length; offset += TerminalProtocol.MaxPayload)
                {
                    int count = Math.Min(TerminalProtocol.MaxPayload, data.Length - offset);
                    await TerminalProtocol.WriteAsync(pipe, TerminalFrameKind.Output, data.AsMemory(offset, count), cancellation);
                }
            }
            byte? result;
            lock (gate) result = exitCode;
            if (result is { } code)
                await TerminalProtocol.WriteAsync(pipe, TerminalFrameKind.Exit, new byte[] { code }, cancellation);
        }
        finally { history.DetachViewer(); }
    }

    private async Task RunSessionAsync(WslTestLifecycle.TerminalRelay relay)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var cancellation = lifetime.Token;
        var input = WriteBrokerAsync(relay.Launcher.StandardInput.BaseStream, cancellation);
        var output = ReadBrokerAsync(relay.Launcher.StandardOutput.BaseStream, cancellation);
        var guardExit = run.Guard.WaitForExitAsync(cancellation);
        var closing = Task.Delay(Timeout.Infinite, cancellation);
        byte? result = null;
        try
        {
            var first = await Task.WhenAny(input, output, guardExit, run.Share?.Completion ?? guardExit, closing);
            await first;
            if (first == output) result = await output;
        }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested)
                Console.Error.WriteLine($"Workbench terminal session closed ({error.GetType().Name}).");
        }
        finally
        {
            lifetime.Cancel();
            commands.Writer.TryComplete();
            try { await relay.DisposeAsync(); }
            catch (Exception error)
            {
                result = null;
                Console.Error.WriteLine($"Workbench terminal cleanup failed ({error.GetType().Name}).");
            }
            try { await Task.WhenAll(input, output, guardExit).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception) when (lifetime.IsCancellationRequested) { }
            if (input.IsCompleted)
            {
                while (commands.Reader.TryRead(out _)) { }
            }
            lock (gate)
            {
                exitCode = result;
                ended = true;
            }
            history.Complete();
        }
    }

    private async Task WriteBrokerAsync(Stream stream, CancellationToken cancellation)
    {
        await foreach (var frame in commands.Reader.ReadAllAsync(cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            await TerminalProtocol.WriteAsync(stream, frame.Kind, frame.Payload, cancellation);
            await stream.FlushAsync(cancellation);
        }
    }

    private async Task<byte> ReadBrokerAsync(Stream stream, CancellationToken cancellation)
    {
        var filter = new VtOutput();
        while (await TerminalProtocol.ReadAsync(stream, cancellation) is { } frame)
        {
            if (frame.Kind is not (TerminalFrameKind.Output or TerminalFrameKind.Exit))
                throw new InvalidDataException("The Linux broker sent an unexpected terminal frame.");

            bool exit = frame.Kind == TerminalFrameKind.Exit;
            string display = filter.Filter(exit ? [] : frame.Payload, flush: exit);
            if (display.Length > 0) await history.AppendAsync(Encoding.UTF8.GetBytes(display), cancellation);
            if (exit) return frame.Payload[0];
        }
        throw new EndOfStreamException("The Linux terminal ended without an exit frame.");
    }
}
