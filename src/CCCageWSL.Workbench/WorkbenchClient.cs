using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using CCCageWSL.Management;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Workbench;

internal sealed class WorkbenchClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(1250);
    private readonly string pipeName;
    private readonly Guid instanceId;
    private readonly Process host;
    private readonly byte[] statusRequest;

    private WorkbenchClient(string pipeName, Guid instanceId, Process host)
    {
        this.pipeName = pipeName;
        this.instanceId = instanceId;
        this.host = host;
        statusRequest = Request(WorkbenchProtocol.Operation);
    }

    internal static WorkbenchClient Attach(string[] arguments)
    {
        if (arguments is not [var pipeName, var instance, var pid]
            || !pipeName.StartsWith(WorkbenchProtocol.PipePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(pipeName.AsSpan(WorkbenchProtocol.PipePrefix.Length), "N", out _)
            || !Guid.TryParseExact(instance, "D", out Guid instanceId) || instanceId == Guid.Empty
            || !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int processId) || processId <= 0)
        {
            throw new ArgumentException("The workbench requires the local management host descriptor.");
        }

        Process host = Process.GetProcessById(processId);
        try
        {
            // Keep a handle to this process for the lifetime of the attachment.
            _ = host.SafeHandle;
            return new WorkbenchClient(pipeName, instanceId, host);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private byte[] Request(string operation) =>
        Encoding.UTF8.GetBytes($$"""{"operation":"{{operation}}","instanceId":"{{instanceId:D}}"}""");

    internal async Task<WorkbenchStatus> ReadAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(statusRequest, cancellation).ConfigureAwait(false);
        return WorkbenchProtocol.Decode(reply.Span, instanceId);
    }

    internal async Task<WorkbenchDiagnosticReport> ReadDiagnosticsAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(WorkbenchDiagnosticsProtocol.Operation), cancellation,
            WorkbenchDiagnosticsProtocol.MaxReplyBytes).ConfigureAwait(false);
        return WorkbenchDiagnosticsProtocol.Decode(reply.Span, instanceId);
    }

    internal async Task<WorkbenchAdmission> SubmitAsync(WorkbenchAction action, CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(WorkbenchProtocol.OperationFor(action)), cancellation).ConfigureAwait(false);
        return WorkbenchProtocol.DecodeAdmission(reply.Span, instanceId, action);
    }

    internal async Task<TerminalOffer> RequestTerminalAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(TerminalProtocol.Operation), cancellation).ConfigureAwait(false);
        return TerminalProtocol.DecodeOffer(reply.Span, instanceId);
    }

    internal async Task<BrowserOffer> RequestBrowserAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(BrowserProtocol.Operation), cancellation).ConfigureAwait(false);
        return BrowserProtocol.DecodeOffer(reply.Span, instanceId);
    }

    internal async Task<WorkbenchProxyCatalog> ReadProxyCatalogAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(WorkbenchProxyProtocol.Catalog), cancellation,
            WorkbenchProxyProtocol.MaxCatalogBytes).ConfigureAwait(false);
        return WorkbenchProxyProtocol.DecodeCatalog(reply.Span, instanceId);
    }

    internal async Task<WorkbenchProxyAdmission> SubmitProxyAsync(WorkbenchProxyAction action, string? url,
        Guid revision, int node, CancellationToken cancellation)
    {
        byte[] request = action switch
        {
            WorkbenchProxyAction.Import => WorkbenchProxyProtocol.EncodeImport(instanceId, url!),
            WorkbenchProxyAction.Apply => WorkbenchProxyProtocol.EncodeApply(instanceId, revision, node),
            _ => Request(WorkbenchProxyProtocol.OperationFor(action))
        };
        try
        {
            var reply = await ExchangeAsync(request, cancellation).ConfigureAwait(false);
            return WorkbenchProxyProtocol.DecodeAdmission(reply.Span, instanceId, action);
        }
        finally { CryptographicOperations.ZeroMemory(request); }
    }

    internal async Task<WorkbenchProjectStatus> ReadProjectAsync(CancellationToken cancellation)
    {
        var reply = await ExchangeAsync(Request(WorkbenchProjectProtocol.Status), cancellation,
            WorkbenchProjectProtocol.MaxStatusBytes).ConfigureAwait(false);
        return WorkbenchProjectProtocol.DecodeStatus(reply.Span, instanceId);
    }

    internal async Task<WorkbenchProjectAdmission> SubmitProjectAsync(WorkbenchProjectAction action, string? selection,
        WorkbenchDirectoryAccess? access, Guid profile, Guid grant, CancellationToken cancellation)
    {
        var request = WorkbenchProjectProtocol.EncodeCommand(instanceId, action, selection, access, profile, grant);
        var reply = await ExchangeAsync(request, cancellation).ConfigureAwait(false);
        return WorkbenchProjectProtocol.DecodeAdmission(reply.Span, instanceId, action);
    }

    internal async Task<NamedPipeClientStream> ConnectPipeAsync(string name, CancellationToken cancellation)
    {
        if (host.HasExited)
        {
            throw new IOException("The management host exited.");
        }
        var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await pipe.ConnectAsync(cancellation).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverId) || serverId != host.Id || host.HasExited)
            {
                throw new InvalidDataException("The pipe does not belong to the attached management host.");
            }
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private async Task<ReadOnlyMemory<byte>> ExchangeAsync(byte[] request, CancellationToken cancellation,
        int capacity = WorkbenchProtocol.MaxStatusBytes)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(RequestTimeout);
        using var pipe = await ConnectPipeAsync(pipeName, deadline.Token).ConfigureAwait(false);
        pipe.ReadMode = PipeTransmissionMode.Message;
        await pipe.WriteAsync(request, deadline.Token).ConfigureAwait(false);
        var response = new byte[Math.Min(capacity, WorkbenchProtocol.MaxStatusBytes)];
        int length = 0;
        do
        {
            if (response.Length == length) Array.Resize(ref response, Math.Min(capacity, length * 2));
            int read = await pipe.ReadAsync(response.AsMemory(length), deadline.Token).ConfigureAwait(false);
            length += read;
            if (read == 0 || (length == capacity && !pipe.IsMessageComplete) || host.HasExited)
            {
                throw new InvalidDataException("The management response is incomplete.");
            }
        } while (!pipe.IsMessageComplete);

        deadline.Token.ThrowIfCancellationRequested();
        return response.AsMemory(0, length);
    }

    public void Dispose() => host.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
