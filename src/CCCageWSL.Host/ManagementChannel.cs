using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Unicode;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class ManagementChannel
{
    private const int StandardRequestBytes = 256;
    private const int MaxRequestBytes = 512 + 6 * WorkbenchProjectProtocol.MaxSelectionLength;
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
            await using var lifecycle = new WorkbenchLifecycle();
            await ServeAsync((pipeName, instanceId) => Console.WriteLine(JsonSerializer.Serialize(
                new { pipeName, instanceId, processId = Environment.ProcessId })),
                shutdown.Token, lifecycle: lifecycle);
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

    internal static async Task<int> ServeAsync(Action<string, Guid> ready, CancellationToken shutdown,
        Func<CancellationToken, Task<WorkbenchObservation>>? readWorkbench = null, WorkbenchLifecycle? lifecycle = null)
    {
        var owner = ManagementIdentity.ReadCurrentHost();
        var instanceId = Guid.NewGuid();
        string pipeName = $"{WorkbenchProtocol.PipePrefix}{Guid.NewGuid():N}";
        using var pipe = CreatePipe(pipeName, owner.LogonSid, bufferSize: StandardRequestBytes);
        var buffer = new byte[MaxRequestBytes];
        ready(pipeName, instanceId);

        int accepted = 0;
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(shutdown);
                ++accepted;
                await ServeConnectionAsync(pipe, buffer, owner, instanceId, readWorkbench, lifecycle, shutdown);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        return accepted;
    }

    internal static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier logonSid,
        PipeTransmissionMode transmission = PipeTransmissionMode.Message, int bufferSize = StandardRequestBytes)
    {
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            logonSid, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, 1, transmission, PipeOptions.Asynchronous,
            bufferSize, bufferSize, security, HandleInheritability.None);
    }

    private static async Task ServeConnectionAsync(
        NamedPipeServerStream pipe, byte[] buffer, ManagementIdentity owner, Guid instanceId,
        Func<CancellationToken, Task<WorkbenchObservation>>? readWorkbench, WorkbenchLifecycle? lifecycle, CancellationToken shutdown)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        deadline.CancelAfter(ClientTimeout);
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
                response = pipe.IsMessageComplete
                    ? await DispatchAsync(buffer.AsMemory(0, read), owner, instanceId, readWorkbench, lifecycle, deadline.Token)
                    : InvalidRequest;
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
            CryptographicOperations.ZeroMemory(buffer);
            pipe.Disconnect();
        }
    }

    private static async ValueTask<byte[]> DispatchAsync(ReadOnlyMemory<byte> request, ManagementIdentity owner, Guid instanceId,
        Func<CancellationToken, Task<WorkbenchObservation>>? readWorkbench, WorkbenchLifecycle? lifecycle,
        CancellationToken cancellation)
    {
        if (!Utf8.IsValid(request.Span))
        {
            return InvalidRequest;
        }

        string? operationName;
        Guid requestedInstance;
        WorkbenchProxyAction? proxyAction;
        WorkbenchProjectProtocol.CommandRequest? project = null;
        string? url = null;
        Guid revision = Guid.Empty;
        int node = 0;
        try
        {
            using var json = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 1 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("operation"u8, out var operation) || operation.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("instanceId"u8, out var id) || id.ValueKind != JsonValueKind.String
                || !id.TryGetGuid(out requestedInstance) || requestedInstance == Guid.Empty)
            {
                return InvalidRequest;
            }

            operationName = operation.GetString();
            proxyAction = WorkbenchProxyProtocol.ParseAction(operationName);
            int count = root.GetPropertyCount();
            if (operationName == WorkbenchProjectProtocol.Command)
            {
                project = WorkbenchProjectProtocol.DecodeCommand(request.Span);
                if (project is null) return InvalidRequest;
            }
            else if (proxyAction == WorkbenchProxyAction.Import)
            {
                if (count != 3 || !root.TryGetProperty("url"u8, out var address) || address.ValueKind != JsonValueKind.String
                    || address.GetString() is not { Length: > 0 and <= WorkbenchProxyProtocol.MaxUrlLength } permitted)
                {
                    return InvalidRequest;
                }
                url = permitted;
            }
            else if (request.Length > StandardRequestBytes)
            {
                return InvalidRequest;
            }
            else if (proxyAction == WorkbenchProxyAction.Apply)
            {
                if (count != 4 || !root.TryGetProperty("revision"u8, out var version) || version.ValueKind != JsonValueKind.String
                    || !version.TryGetGuid(out revision) || revision == Guid.Empty
                    || !root.TryGetProperty("node"u8, out var choice) || choice.ValueKind != JsonValueKind.Number
                    || !choice.TryGetInt32(out node) || node is < 1 or > 4096)
                {
                    return InvalidRequest;
                }
            }
            else if (count != 2)
            {
                return InvalidRequest;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return InvalidRequest;
        }

        if (requestedInstance != instanceId)
        {
            return Forbidden;
        }

        return operationName switch
        {
            "status" => Offline,
            WorkbenchProtocol.Operation when lifecycle is not null =>
                WorkbenchProtocol.Encode(instanceId, await lifecycle.ReadAsync(cancellation)),
            WorkbenchProtocol.Operation when readWorkbench is not null =>
                WorkbenchProtocol.Encode(instanceId, (await readWorkbench(cancellation)).ToStatus()),
            WorkbenchDiagnosticsProtocol.Operation when lifecycle is not null =>
                WorkbenchDiagnosticsProtocol.Encode(instanceId, await lifecycle.ReadDiagnosticsAsync(cancellation)),
            TerminalProtocol.Operation when lifecycle is not null =>
                TerminalProtocol.EncodeOffer(lifecycle.OpenTerminal(owner, instanceId)),
            BrowserProtocol.Operation when lifecycle is not null =>
                BrowserProtocol.EncodeOffer(lifecycle.OpenBrowser(owner, instanceId)),
            WorkbenchProxyProtocol.Catalog when lifecycle is not null =>
                WorkbenchProxyProtocol.EncodeCatalog(instanceId, lifecycle.ReadProxyCatalog()),
            WorkbenchProjectProtocol.Status when lifecycle is not null =>
                WorkbenchProjectProtocol.EncodeStatus(instanceId, await lifecycle.ReadProjectAsync(cancellation)),
            _ when lifecycle is not null && project is not null =>
                WorkbenchProjectProtocol.EncodeAdmission(instanceId, project.Action, lifecycle.SubmitProject(project)),
            _ when lifecycle is not null && proxyAction is { } proxy =>
                WorkbenchProxyProtocol.EncodeAdmission(instanceId, proxy, lifecycle.SubmitProxy(proxy, url, revision, node)),
            _ when lifecycle is not null && WorkbenchProtocol.ParseAction(operationName) is { } action =>
                WorkbenchProtocol.EncodeAdmission(instanceId, action, lifecycle.Submit(action)),
            _ => Forbidden
        };
    }
}
