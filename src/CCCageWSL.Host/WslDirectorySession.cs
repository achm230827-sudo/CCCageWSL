using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Text;

namespace CCCageWSL.Host;

internal enum DirectoryFixtureKind { Authorization, Sharing, PathBoundary, ProjectWorkflow, StorageRecovery }

internal enum CoexistenceStage { Save, Revoke, Fault, Restore }
internal sealed record WslCoexistence(string Project, CoexistenceStage Stage);

[SupportedOSPlatform("windows")]
internal sealed record WslDirectoryFixture(
    string RecordDirectory, byte[] ProbeInput, Func<DirectoryGrants, CancellationToken, Task> Configure,
    Func<DirectoryGrants, DirectoryRequest, DirectoryDecision, CancellationToken, Task<bool>> Observe,
    DirectoryFixtureKind Kind = DirectoryFixtureKind.Authorization, WslCoexistence? Coexistence = null)
{
    internal bool Mount => Kind != DirectoryFixtureKind.Authorization;

    internal Guid ReadMountGrant()
    {
        if (ProbeInput.Length != 33 || ProbeInput[^1] != (byte)'\n'
            || !Guid.TryParseExact(Encoding.ASCII.GetString(ProbeInput, 0, 32), "N", out var id) || id == Guid.Empty)
        {
            throw new SecurityException("The Windows share selection is invalid.");
        }
        return id;
    }
}

[SupportedOSPlatform("windows")]
internal static class WslDirectorySession
{
    private const int HeaderBytes = 35;
    private const int MaxPathBytes = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task RunAsync(Process launcher, byte[] package, Guid resource, Guid generation, Guid challenge,
        Action verifyLaunch, DirectoryGrants grants, WslDirectoryFixture fixture, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        Stream requestStream = launcher.StandardOutput.BaseStream;
        Stream replyStream = launcher.StandardInput.BaseStream;
        string phase = fixture.Mount ? "P203" : "P202";
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task diagnostics = ReadDiagnosticsAsync(launcher.StandardError, phase, probe);
        try
        {
            await replyStream.WriteAsync(package, token).AsTask().WaitAsync(token);
            await replyStream.FlushAsync(token).WaitAsync(token);
            await BeginAsync(requestStream, replyStream, resource, generation, challenge, phase, verifyLaunch, token);
            Task<BusinessChannel.Frame?>? finalRead = null;
            bool more;
            do
            {
                var read = BusinessChannel.ReadFrameAsync(requestStream, token);
                if ((fixture.Kind == DirectoryFixtureKind.PathBoundary || fixture.Coexistence is not null)
                    && await Task.WhenAny(read, probe.Task).WaitAsync(token) == probe.Task)
                {
                    finalRead = read;
                    break;
                }
                var frame = await read.WaitAsync(token);
                more = await DispatchAsync(frame, replyStream, verifyLaunch, grants, fixture, token);
            } while (more);

            if (fixture.Coexistence?.Stage == CoexistenceStage.Fault)
            {
                await replyStream.DisposeAsync();
                Console.WriteLine("P207_DISCONNECT host-file-reply=closed");
            }
            await probe.Task.WaitAsync(token);
            await replyStream.DisposeAsync();
            await launcher.WaitForExitAsync(token);
            await diagnostics.WaitAsync(token);
            if (launcher.ExitCode != 0 || (finalRead is not null && await finalRead.WaitAsync(token) is not null))
            {
                throw new IOException("The owned directory launcher did not exit cleanly.");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The managed directory channel did not finish in time.");
        }
        finally
        {
            await replyStream.DisposeAsync();
            if (fixture.Coexistence is not null && !launcher.HasExited)
            {
                using var retirement = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    await launcher.WaitForExitAsync(retirement.Token);
                }
                catch (OperationCanceledException) when (retirement.IsCancellationRequested)
                {
                    Console.Error.WriteLine("The owned launcher did not retire before the targeted stop.");
                }
            }
        }
    }

    internal static async Task ServeMountedAsync(Process backend, Guid resource, Guid generation, Guid challenge,
        Action verifyLaunch, DirectoryGrants grants, WslDirectoryFixture fixture, CancellationToken token)
    {
        Stream request = backend.StandardOutput.BaseStream;
        Stream reply = backend.StandardInput.BaseStream;
        var diagnostics = backend.StandardError.ReadToEndAsync(token);
        await BeginAsync(request, reply, resource, generation, challenge, "P203", verifyLaunch, token);
        Console.WriteLine("P208_FILE_CHANNEL generation=matched service=P203");
        while (await BusinessChannel.ReadFrameAsync(request, token).WaitAsync(token) is { } frame)
        {
            if (!await DispatchAsync(frame, reply, verifyLaunch, grants, fixture, token))
            {
                throw new IOException("The mounted directory observer stopped the owned file channel.");
            }
        }
        await backend.WaitForExitAsync(token);
        Console.Write(await diagnostics);
        if (backend.ExitCode != 0)
        {
            throw new IOException($"The owned sharing backend exited with status {backend.ExitCode}.");
        }
    }

    internal static async Task ServeWorkbenchAsync(Process backend, Guid resource, Guid generation, Guid challenge,
        Guid main, Action verifyLaunch, DirectoryGrants grants, TaskCompletionSource<bool> ready, CancellationToken token)
    {
        Stream request = backend.StandardOutput.BaseStream;
        Stream reply = backend.StandardInput.BaseStream;
        await BeginAsync(request, reply, resource, generation, challenge, "P203", verifyLaunch, token);
        ready.TrySetResult(true);
        while (await BusinessChannel.ReadFrameAsync(request, token).WaitAsync(token) is { } frame)
        {
            if (frame.Kind != BusinessChannel.Kind.DirectoryRequest)
            {
                throw new IOException("The workbench file channel carried an unrelated frame.");
            }
            verifyLaunch();
            await grants.RespondWorkbenchAsync(challenge, main, ReadRequest(frame.Body),
                (decision, data) => ReplyAsync(reply, (byte)decision, data, token), token);
        }
    }

    private static async Task BeginAsync(Stream request, Stream reply, Guid resource, Guid generation, Guid challenge,
        string service, Action verifyLaunch, CancellationToken token)
    {
        await BusinessChannel.VerifyGreetingAsync(request, resource, generation, challenge, token, service).WaitAsync(token);
        verifyLaunch();
        await BusinessChannel.WriteFrameAsync(reply, BusinessChannel.Kind.Begin, ReadOnlyMemory<byte>.Empty, token);
    }

    private static async Task<bool> DispatchAsync(BusinessChannel.Frame? frame, Stream replyStream, Action verifyLaunch,
        DirectoryGrants grants, WslDirectoryFixture fixture, CancellationToken token)
    {
        if (frame?.Kind != BusinessChannel.Kind.DirectoryRequest)
        {
            throw new IOException("The owned directory channel closed or carried an unrelated frame.");
        }
        verifyLaunch();
        var request = ReadRequest(frame.Body);
        if (!fixture.Mount && request.Operation is not (DirectoryOperation.Read or DirectoryOperation.Write))
        {
            request = request with { Operation = 0 };
        }
        var decision = await grants.RespondAsync(request, (result, data) => ReplyAsync(replyStream,
            fixture.Mount ? (byte)result : result == DirectoryDecision.Allowed ? (byte)0 : (byte)1, data, token), token);
        return await fixture.Observe(grants, request, decision, token);
    }

    private static Task ReplyAsync(Stream stream, byte decision, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var reply = new byte[1 + data.Length];
        reply[0] = decision;
        data.CopyTo(reply.AsMemory(1));
        return BusinessChannel.WriteFrameAsync(stream, BusinessChannel.Kind.DirectoryReply, reply, token);
    }

    private static DirectoryRequest ReadRequest(byte[] body)
    {
        if (body.Length < HeaderBytes)
        {
            return new(Guid.Empty, 0, "", []);
        }
        var operation = (DirectoryOperation)body[0];
        bool parsed = Guid.TryParseExact(Encoding.ASCII.GetString(body, 1, 32), "N", out var grant);
        int length = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(33, 2));
        if (!parsed || grant == Guid.Empty || length > MaxPathBytes || body.Length < HeaderBytes + length)
        {
            return new(grant, 0, "", []);
        }
        try
        {
            return new(grant, operation, StrictUtf8.GetString(body, HeaderBytes, length), body[(HeaderBytes + length)..]);
        }
        catch (DecoderFallbackException)
        {
            return new(grant, 0, "", []);
        }
    }

    private static async Task ReadDiagnosticsAsync(StreamReader input, string phase, TaskCompletionSource probe)
    {
        while (await input.ReadLineAsync() is { } line)
        {
            Console.WriteLine(line);
            if (line == $"{phase}_WORKLOAD_OK")
            {
                probe.TrySetResult();
            }
            else if (line.StartsWith($"{phase}_SCOPE_FAILURE", StringComparison.Ordinal))
            {
                probe.TrySetException(new SecurityException(line));
            }
        }
        probe.TrySetException(new IOException("The Linux probe ended before verifying both managed processes."));
    }
}
