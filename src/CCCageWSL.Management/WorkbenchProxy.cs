using System.Text.Json;
using System.Text.Json.Serialization;

namespace CCCageWSL.Management;

public enum WorkbenchProxyAction { Import, Refresh, Apply }
public enum WorkbenchProxyAdmission { Accepted, Busy, Unavailable, StaleCatalog }
public enum WorkbenchProxyResult { Loaded, InvalidSubscription, SubscriptionFailed, NoSupportedNodes, Applied, ApplyFailed }

public sealed record WorkbenchProxyCompletion(WorkbenchProxyAction Action, WorkbenchProxyResult Result);

public sealed record WorkbenchProxyStatus(Guid Revision, bool CanRefresh, WorkbenchProxyAction? Pending,
    WorkbenchProxyCompletion? Completion)
{
    internal bool IsValid() => (CanRefresh || Revision == Guid.Empty)
        && (Pending is null || Enum.IsDefined(Pending.Value) && Completion is null)
        && (Completion is null || Enum.IsDefined(Completion.Action) && Enum.IsDefined(Completion.Result));
}

public sealed record WorkbenchProxyOption(int Number, string Protocol)
{
    [JsonIgnore]
    public string Label => $"节点 {Number}";
    [JsonIgnore]
    public string Display => $"{Label} · {Protocol}";
}

public sealed record WorkbenchProxyCatalog(Guid Revision, WorkbenchProxyOption[] Nodes, int Skipped);

public static class WorkbenchProxyProtocol
{
    public const int MaxUrlLength = 4096;
    public const int MaxCatalogBytes = 256 * 1024;
    public const string Catalog = "workbench-proxy-catalog";

    public static string OperationFor(WorkbenchProxyAction action) => action switch
    {
        WorkbenchProxyAction.Import => "workbench-subscription-import",
        WorkbenchProxyAction.Refresh => "workbench-subscription-refresh",
        WorkbenchProxyAction.Apply => "workbench-proxy-apply",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public static WorkbenchProxyAction? ParseAction(string? operation) => operation switch
    {
        "workbench-subscription-import" => WorkbenchProxyAction.Import,
        "workbench-subscription-refresh" => WorkbenchProxyAction.Refresh,
        "workbench-proxy-apply" => WorkbenchProxyAction.Apply,
        _ => null
    };

    public static byte[] EncodeImport(Guid instanceId, string url) => JsonSerializer.SerializeToUtf8Bytes(
        new { operation = OperationFor(WorkbenchProxyAction.Import), instanceId, url }, WorkbenchProtocol.WireJson);

    public static byte[] EncodeApply(Guid instanceId, Guid revision, int node) => JsonSerializer.SerializeToUtf8Bytes(
        new { operation = OperationFor(WorkbenchProxyAction.Apply), instanceId, revision, node }, WorkbenchProtocol.WireJson);

    public static byte[] EncodeAdmission(Guid instanceId, WorkbenchProxyAction action, WorkbenchProxyAdmission admission) =>
        JsonSerializer.SerializeToUtf8Bytes(new AdmissionReply(instanceId, action, admission), WorkbenchProtocol.WireJson);

    public static WorkbenchProxyAdmission DecodeAdmission(ReadOnlySpan<byte> message, Guid instanceId, WorkbenchProxyAction action)
    {
        var reply = JsonSerializer.Deserialize<AdmissionReply>(message, WorkbenchProtocol.WireJson);
        if (reply is null || instanceId == Guid.Empty || reply.InstanceId != instanceId
            || reply.Action != action || !Enum.IsDefined(reply.Admission))
        {
            throw new InvalidDataException("The proxy operation admission could not be verified.");
        }
        return reply.Admission;
    }

    public static byte[] EncodeCatalog(Guid instanceId, WorkbenchProxyCatalog catalog) =>
        JsonSerializer.SerializeToUtf8Bytes(new CatalogReply(instanceId, catalog), WorkbenchProtocol.WireJson);

    public static WorkbenchProxyCatalog DecodeCatalog(ReadOnlySpan<byte> message, Guid instanceId)
    {
        var reply = JsonSerializer.Deserialize<CatalogReply>(message, WorkbenchProtocol.WireJson);
        if (reply?.Catalog is not { Nodes: { Length: <= 4096 } nodes } catalog || instanceId == Guid.Empty
            || reply.InstanceId != instanceId || (catalog.Revision == Guid.Empty) != (nodes.Length == 0)
            || catalog.Skipped < 0 || catalog.Skipped > 4096 - nodes.Length
            || nodes.Any(node => node is null || node.Number < 1 || node.Number > nodes.Length + catalog.Skipped
                || node.Protocol is not ("Shadowsocks" or "Trojan"))
            || nodes.Select(node => node.Number).Distinct().Count() != nodes.Length)
        {
            throw new InvalidDataException("The host returned an invalid proxy catalog.");
        }
        return catalog;
    }

    private sealed record AdmissionReply(Guid InstanceId, WorkbenchProxyAction Action, WorkbenchProxyAdmission Admission);
    private sealed record CatalogReply(Guid InstanceId, WorkbenchProxyCatalog Catalog);
}
