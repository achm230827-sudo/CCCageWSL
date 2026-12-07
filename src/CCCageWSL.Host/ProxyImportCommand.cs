using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CCCageWSL.Host;

internal static class ProxyImportCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static int Run(string? localPath)
    {
        if (localPath is null && !Console.IsInputRedirected)
        {
            return Fail(new("input_required", "Provide the subscription YAML body on standard input."));
        }
        try
        {
            ProxyImportResult result;
            if (localPath is null)
            {
                using var input = Console.OpenStandardInput();
                result = ProxyConfigImporter.FromSubscription(input);
            }
            else
            {
                result = ProxyConfigImporter.FromLocalFile(localPath);
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                imported = result.Nodes.Count,
                protocols = result.Nodes.Select(node => node.Protocol == ProxyProtocol.Shadowsocks
                    ? "ss" : node.Protocol.ToString().ToLowerInvariant()).Distinct(),
                skipped = result.Skipped
            }, Json));
            return 0;
        }
        catch (ProxyImportException error)
        {
            return Fail(error.Diagnostic);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return Fail(localPath is null
                ? new("subscription_read_failed", "Could not read the subscription input.")
                : new("file_read_failed", "Could not read the selected local YAML file."));
        }
    }

    private static int Fail(ProxyImportDiagnostic diagnostic)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = diagnostic }, Json));
        return 1;
    }
}
