using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

[SupportedOSPlatform("windows")]
internal static class Program
{
    private const string PipePrefix = "cccagewsl-management-";
    private const string Offline = """{"status":"offline"}""";
    private const string Forbidden = """{"error":"forbidden"}""";
    private const string InvalidRequest = """{"error":"invalid_request"}""";
    private const int ConnectTimeoutMs = 3_000;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(12);

    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not [var dotnet, var hostAssembly])
        {
            Console.Error.WriteLine("Run the host management tests with dotnet and host assembly paths on Windows.");
            return 2;
        }

        try
        {
            await RunTestsAsync(dotnet, hostAssembly);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunTestsAsync(string dotnet, string hostAssembly)
    {
        var startInfo = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(hostAssembly);
        startInfo.ArgumentList.Add("serve-management");
        using var host = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the fixture host.");
        Task<string> errors = host.StandardError.ReadToEndAsync();

        try
        {
            string endpoint = await host.StandardOutput.ReadLineAsync().WaitAsync(TestTimeout)
                ?? throw new InvalidOperationException("The fixture host exited before opening its management pipe.");
            using var descriptor = JsonDocument.Parse(endpoint);
            string pipeName = descriptor.RootElement.GetProperty("pipeName").GetString() ?? string.Empty;
            Guid instanceId = descriptor.RootElement.GetProperty("instanceId").GetGuid();
            if (!pipeName.StartsWith(PipePrefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(pipeName.AsSpan(PipePrefix.Length), "N", out _)
                || instanceId == Guid.Empty)
            {
                throw new InvalidOperationException("The fixture host returned an invalid endpoint descriptor.");
            }

            string status = Request("status", instanceId);
            await AssertResponseAsync(pipeName, "authorized status", status, Offline);
            await CheckAclAsync(pipeName);
            AssertAnonymousConnectDenied(pipeName);
            await AssertResponseAsync(pipeName, "unverifiable client identity", status, Forbidden,
                TokenImpersonationLevel.Anonymous);
            await AssertResponseAsync(pipeName, "foreign instance", Request("status", Guid.NewGuid()), Forbidden);

            foreach (string operation in new[]
            {
                "execute-windows-command", "set-egress-policy", "read-proxy-credentials", "fetch-subscription", "resolve-selected-node",
                "resolve-business-dns"
            })
            {
                await AssertResponseAsync(pipeName, operation, Request(operation, instanceId), Forbidden);
            }

            (string Name, string Payload)[] invalidRequests =
            [
                ("arbitrary bootstrap URL", $$"""{"operation":"fetch-subscription","instanceId":"{{instanceId:D}}","url":"https://unapproved.p109.example/"}"""),
                ("arbitrary bootstrap name", $$"""{"operation":"resolve-selected-node","instanceId":"{{instanceId:D}}","name":"unapproved.p109.example"}"""),
                ("missing parameter", """{"operation":"status"}"""),
                ("extra identity parameter", $$"""{"operation":"status","instanceId":"{{instanceId:D}}","callerSid":"fixture"}"""),
                ("duplicate operation", $$"""{"operation":"status","operation":"status","instanceId":"{{instanceId:D}}"}"""),
                ("non-string instance ID", """{"operation":"status","instanceId":123}"""),
                ("invalid instance ID", """{"operation":"status","instanceId":"fixture"}"""),
                ("empty instance ID", Request("status", Guid.Empty)),
                ("padded instance ID", $$"""{"operation":"status","instanceId":" {{instanceId:D}} "}"""),
                ("malformed JSON", "{"),
                ("trailing JSON", status + "{}"),
                ("invalid Unicode escape", $$"""{"operation":"stat\uD800","instanceId":"{{instanceId:D}}"}"""),
                ("oversized message", status.PadRight(257))
            ];
            foreach (var (name, payload) in invalidRequests)
            {
                await AssertResponseAsync(pipeName, name, payload, InvalidRequest);
            }
            await AssertResponseAsync(pipeName, "unverifiable caller with arbitrary bootstrap URL", invalidRequests[0].Payload,
                Forbidden, TokenImpersonationLevel.Anonymous);
            await AssertResponseAsync(pipeName, "invalid UTF-8", new byte[] { 0xff }, InvalidRequest);
            await AssertResponseAsync(pipeName, "maximum size message", status.PadRight(256), Offline);
            await AssertIdleClientClosedAsync(pipeName);
            await AssertResponseAsync(pipeName, "authorized status after denials and timeout", status, Offline);
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill();
            }

            await host.WaitForExitAsync().WaitAsync(TestTimeout);
            string diagnostics = await errors.WaitAsync(TestTimeout);
            if (diagnostics.Length != 0)
            {
                Console.Error.Write(diagnostics);
            }
        }
    }

    private static string Request(string operation, Guid instanceId) =>
        $$"""{"operation":"{{operation}}","instanceId":"{{instanceId:D}}"}""";

    private static NamedPipeClientStream CreateClient(
        string pipeName, TokenImpersonationLevel level, PipeAccessRights rights = PipeAccessRights.ReadWrite) =>
        new(".", pipeName, rights, PipeOptions.Asynchronous, level, HandleInheritability.None);

    private static Task AssertResponseAsync(
        string pipeName, string name, string request, string expected,
        TokenImpersonationLevel level = TokenImpersonationLevel.Identification) =>
        AssertResponseAsync(pipeName, name, Encoding.UTF8.GetBytes(request), expected, level);

    private static async Task AssertResponseAsync(
        string pipeName, string name, byte[] request, string expected,
        TokenImpersonationLevel level = TokenImpersonationLevel.Identification)
    {
        using var client = CreateClient(pipeName, level);
        using var deadline = new CancellationTokenSource(TestTimeout);
        await client.ConnectAsync(ConnectTimeoutMs, deadline.Token);
        client.ReadMode = PipeTransmissionMode.Message;
        await client.WriteAsync(request, deadline.Token);

        var buffer = new byte[128];
        int read = await client.ReadAsync(buffer, deadline.Token);
        string response = Encoding.UTF8.GetString(buffer, 0, read);
        if (!client.IsMessageComplete || response != expected)
        {
            throw new InvalidOperationException($"{name} expected '{expected}', got '{response}'.");
        }

        Console.WriteLine($"PASS {name} {response}");
    }

    private static async Task CheckAclAsync(string pipeName)
    {
        using var client = CreateClient(
            pipeName, TokenImpersonationLevel.Identification, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions);
        await client.ConnectAsync(ConnectTimeoutMs);
        PipeSecurity acl = client.GetAccessControl();
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>().ToArray();
        var allow = rules.Single(rule => rule.AccessControlType == AccessControlType.Allow);
        var deny = rules.Single(rule => rule.AccessControlType == AccessControlType.Deny);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        if (!acl.AreAccessRulesProtected || rules.Length != 2
            || !allow.IdentityReference.Value.StartsWith("S-1-5-5-", StringComparison.Ordinal)
            || allow.PipeAccessRights != (PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize)
            || !deny.IdentityReference.Equals(network) || deny.PipeAccessRights != PipeAccessRights.FullControl)
        {
            throw new InvalidOperationException("The pipe ACL did not limit access to the Windows logon session and deny NETWORK.");
        }

        Console.WriteLine("PASS Windows pipe ACL permits only the logon SID and denies NETWORK");
    }

    private static void AssertAnonymousConnectDenied(string pipeName)
    {
        using var client = CreateClient(pipeName, TokenImpersonationLevel.Identification);
        if (!ImpersonateAnonymousToken(GetCurrentThread()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create the Windows anonymous token fixture.");
        }

        bool denied = false;
        try
        {
            client.Connect(ConnectTimeoutMs);
        }
        catch (UnauthorizedAccessException)
        {
            denied = true;
        }
        finally
        {
            if (!RevertToSelf())
            {
                Environment.FailFast("Could not restore the test thread identity.");
            }
        }

        if (!denied)
        {
            throw new InvalidOperationException("The Windows anonymous token opened the management pipe.");
        }

        Console.WriteLine("PASS Windows anonymous token denied at pipe open");
    }

    private static async Task AssertIdleClientClosedAsync(string pipeName)
    {
        using var client = CreateClient(pipeName, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(ConnectTimeoutMs);
        using var deadline = new CancellationTokenSource(TestTimeout);
        try
        {
            if (await client.ReadAsync(new byte[1], deadline.Token) != 0)
            {
                throw new InvalidOperationException("The host sent data to an idle client.");
            }
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 109 or 232 or 233)
        {
            // Windows can report a closed pipe as EOF or as a pipe error.
        }

        Console.WriteLine("PASS idle connection closed at the server deadline");
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateAnonymousToken(IntPtr threadHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();
}
