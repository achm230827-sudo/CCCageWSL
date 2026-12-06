using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Web;

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchClaudeFixture
{
    private const string BrowserHost = "signin.p308.test";
    private string hostProbe = "not-run";
    private string phase = "no-authorization";
    internal string HostProbe => Volatile.Read(ref hostProbe);
    internal bool CallbackPrivate => HostProbe is "refused" or "timed-out";
    internal string Phase => Volatile.Read(ref phase);

    internal byte[]? Page(string path)
    {
        if (!path.StartsWith("/authorize?", StringComparison.Ordinal) || path.Length > 512) return null;
        Volatile.Write(ref phase, "authorize-path");
        var query = HttpUtility.ParseQueryString(path["/authorize?".Length..]);
        if (query["response_type"] != "code" || query["client_id"] != "p308-local") return null;
        Volatile.Write(ref phase, "authorize-client");
        if (query["code_challenge_method"] != "S256" || query["state"] is not { Length: 64 } state
            || !state.All(Uri.IsHexDigit) || query["code_challenge"] != "fixture_P308_S256_challenge_only_a_synthetic_test") return null;
        Volatile.Write(ref phase, "authorize-parameters");
        if (!Uri.TryCreate(query["redirect_uri"], UriKind.Absolute, out var callback) || callback.Port <= 1080
            || callback.AbsoluteUri != $"http://127.0.0.1:{callback.Port.ToString(CultureInfo.InvariantCulture)}/callback")
        {
            return null;
        }
        Volatile.Write(ref phase, "loopback-target");
        using (var client = new TcpClient())
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                client.ConnectAsync(IPAddress.Loopback, callback.Port, deadline.Token).AsTask().GetAwaiter().GetResult();
                Volatile.Write(ref hostProbe, "connected");
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
            {
                Volatile.Write(ref hostProbe, "refused");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Volatile.Write(ref hostProbe, "timed-out");
            }
            if (!CallbackPrivate) return null;
        }
        Volatile.Write(ref phase, "redirected");
        string target = WebUtility.HtmlEncode($"{callback.AbsoluteUri}?code=fixture-p308-code-canary&state={state}");
        return Encoding.UTF8.GetBytes($"<!doctype html><meta http-equiv=\"refresh\" content=\"0; url={target}\"><title>P3-08 synthetic sign-in</title>");
    }

    internal void Check(BootstrapNetworkTests.HttpsFixture site, DohFixture doh, MihomoRuntimeTests.EchoProbe echo, int a, int b)
    {
        if (!CallbackPrivate
            || !site.Requests.Any(request => request.Sni == BrowserHost && request.Line.StartsWith("GET /authorize?", StringComparison.Ordinal))
            || site.Requests.Any(request => request.Sni != BrowserHost || request.Source != a)
            || !doh.Queries.Any(query => query.Name == BrowserHost && query.Pid == a)
            || !doh.Queries.Any(query => query.Name == "api.p308.test" && query.Pid == a)
            || doh.Queries.Any(query => query.Pid != a)
            || echo.Total != echo.Count(a) || echo.Count(a) < 3 || echo.Count(b) != 0)
        {
            throw new InvalidOperationException("The synthetic sign-in routing or callback boundary did not verify.");
        }
        Console.WriteLine($"P308_ROUTE Firefox=TLS+DNS CLI=CONNECT+DNS selected=A alternate=0 direct=0 WindowsCallback={HostProbe}");
    }
}
