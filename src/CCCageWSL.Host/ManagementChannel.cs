using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Unicode;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class ManagementChannel
{
    private const int MaxRequestBytes = 256;
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(5);
    private static readonly byte[] Offline = """{"status":"offline"}"""u8.ToArray();
    private static readonly byte[] Forbidden = """{"error":"forbidden"}"""u8.ToArray();
    private static readonly byte[] InvalidRequest = """{"error":"invalid_request"}"""u8.ToArray();

    public static async Task<int> RunAsync()
    {
        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, args) =>
        {
            args.Cancel = true;
            shutdown.Cancel();
        };
        Console.CancelKeyPress += cancel;

        try
        {
            await ServeAsync((pipeName, instanceId) => Console.WriteLine(JsonSerializer.Serialize(new { pipeName, instanceId })),
                shutdown.Token);
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            Console.Error.WriteLine($"Windows management channel failed ({error.GetType().Name}).");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    internal static async Task<int> ServeAsync(Action<string, Guid> ready, CancellationToken shutdown)
    {
        var owner = ManagementIdentity.ReadCurrentHost();
        var instanceId = Guid.NewGuid();
        string pipeName = $"cccagewsl-management-{Guid.NewGuid():N}";
        using var pipe = CreatePipe(pipeName, owner.LogonSid);
        ready(pipeName, instanceId);

        int accepted = 0;
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(shutdown);
                ++accepted;
                await ServeConnectionAsync(pipe, owner, instanceId, shutdown);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        return accepted;
    }

    private static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier logonSid)
    {
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            logonSid, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous,
            MaxRequestBytes, MaxRequestBytes, security, HandleInheritability.None);
    }

    private static async Task ServeConnectionAsync(
        NamedPipeServerStream pipe, ManagementIdentity owner, Guid instanceId, CancellationToken shutdown)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        deadline.CancelAfter(ClientTimeout);
        var buffer = new byte[MaxRequestBytes];

        try
        {
            int read = await pipe.ReadAsync(buffer, deadline.Token);
            if (read == 0)
            {
                return;
            }

            byte[] response = Forbidden;
            if (owner.MatchesClient(pipe))
            {
                response = pipe.IsMessageComplete ? Dispatch(buffer.AsMemory(0, read), instanceId) : InvalidRequest;
            }

            await pipe.WriteAsync(response, deadline.Token);
            while (await pipe.ReadAsync(buffer, deadline.Token) != 0)
            {
                // Wait for the client to read the response and close. Discard further input.
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Release the pipe when the connection deadline elapses or the host stops.
        }
        catch (IOException)
        {
            // A peer can close the pipe at any point in the exchange.
        }
        finally
        {
            pipe.Disconnect();
        }
    }

    private static byte[] Dispatch(ReadOnlyMemory<byte> request, Guid instanceId)
    {
        if (!Utf8.IsValid(request.Span))
        {
            return InvalidRequest;
        }

        try
        {
            using var json = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 1 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 2
                || !root.TryGetProperty("operation"u8, out var operation) || operation.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("instanceId"u8, out var id) || id.ValueKind != JsonValueKind.String
                || !id.TryGetGuid(out var requestedInstance) || requestedInstance == Guid.Empty)
            {
                return InvalidRequest;
            }

            return operation.ValueEquals("status"u8) && requestedInstance == instanceId ? Offline : Forbidden;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return InvalidRequest;
        }
    }
}
