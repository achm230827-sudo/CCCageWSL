using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    internal const string BrowserAttested =
        "P307_ATTESTED uid=20001 gid=20001 caps=0 nnp=1 seccomp=2 content-filters=additional private-net-ns=matched unix-rfb=0600";

    internal async Task<BrowserRelay> StartBrowserAsync(WorkbenchRun run, Guid ticket, CancellationToken cancellation,
        BrowserTestProfile? fixture)
    {
        if (ticket == Guid.Empty || !run.IsAlive || !HasGeneration(run.Generation) || !await IsVerifiedRunningAsync())
        {
            throw new SecurityException("The browser requires a verified, active product generation.");
        }
        string[] digests;
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            digests =
            [
                WriteExecutable(writer, Path.Combine(repository, ".artifacts", "P1-04", "gate"), "gate"),
                WriteExecutable(writer, Path.Combine(repository, ".artifacts", "P3-07", "session"), "browser-session")
            ];
            using var scope = new MemoryStream(Encoding.UTF8.GetBytes(ReadScript("P307.scope.sh")));
            WriteEntry(writer, "scope.sh", scope, executable: false);
            using var policies = new MemoryStream(BrowserPolicies(fixture));
            WriteEntry(writer, "policies.json", policies, executable: false);
            if (fixture is not null)
            {
                using var certificate = new MemoryStream(Encoding.ASCII.GetBytes(fixture.CertificatePem));
                WriteEntry(writer, "test-ca.pem", certificate, executable: false);
            }
            using var configuration = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
                BuildBrowserConfig(run.ClaudeBuild is not null, fixture?.ClaudeFixture == true)));
            WriteEntry(writer, "config.template", configuration, executable: false);
        }

        cancellation.ThrowIfCancellationRequested();
        var process = WslHost.StartGuard(name, ReadScript("P307.storage.sh") + "\n" + ReadScript("P308.storage.sh")
            + "\n" + ReadWorkbenchAttachment("P307.start.sh"),
            [resourceId.ToString("D"), run.Generation.ToString("N"), ticket.ToString("N"),
                archive.Length.ToString(CultureInfo.InvariantCulture), BrowserBuild, ..digests, fixture?.Key.ToString("N") ?? "-",
                run.ClaudeBuild ?? "-"]);
        var relay = new BrowserRelay(process);
        try
        {
            await relay.Input.WriteAsync(archive.GetBuffer().AsMemory(0, checked((int)archive.Length)), cancellation);
            await relay.Input.FlushAsync(cancellation);
            await BusinessChannel.VerifyGreetingAsync(relay.Output, resourceId, run.Generation, ticket, cancellation, service: "P307");
            if (!await relay.Attested.WaitAsync(cancellation) || !run.IsAlive || !HasGeneration(run.Generation) || process.HasExited)
            {
                throw new SecurityException("The browser processes or private display did not verify.");
            }
            verifyOwnership();
            return relay;
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }
    }

    private static byte[] BrowserPolicies(BrowserTestProfile? fixture)
    {
        using var source = OpenResource("P307.policies.json");
        var root = JsonNode.Parse(source) ?? throw new InvalidDataException("The browser policy is unavailable.");
        if (fixture is not null)
        {
            if (fixture.Key == Guid.Empty) throw new ArgumentException("A dedicated browser test profile is required.");
            var policies = root["policies"]!;
            policies["Certificates"] = JsonNode.Parse("""{"Install":["/tmp/p307-test-ca.pem"]}""");
            if (!fixture.UseProxy) policies["Proxy"] = JsonNode.Parse("""{"Mode":"none","Locked":true}""");
        }
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static JsonNode BuildBrowserConfig(bool claude, bool claudeFixture)
    {
        using var baseline = OpenResource("P104.config.json");
        var config = JsonNode.Parse(baseline) ?? throw new InvalidDataException("The product isolation template is absent.");
        config["hostname"] = "cccage-browser";
        config["root"]!["path"] = "@ROOTFS@";
        var process = config["process"]!;
        process["cwd"] = "/tmp";
        process["args"] = new JsonArray("/gate", "@NET@", "@MNT@", "@PID@", "@IPC@", claude ? "browser-claude" : "browser", "@ATTACHED@",
            "@PROFILE_INODE@", "@RESOURCE@", "@GENERATION@", "@TICKET@");
        process["env"] = new JsonArray("PATH=/usr/bin:/bin", "HOME=/profile", "XDG_RUNTIME_DIR=/tmp/runtime",
            "XDG_CACHE_HOME=/tmp/cache", "DISPLAY=:57", "GDK_BACKEND=x11", "MOZ_ENABLE_WAYLAND=0", "NO_AT_BRIDGE=1",
            "LIBGL_ALWAYS_SOFTWARE=1", "LC_ALL=C.UTF-8", "DBUS_SESSION_BUS_ADDRESS=unix:path=/tmp/no-session-bus");
        var mounts = config["mounts"]!.AsArray();
        if (claude) AddClaudeHandoffMount(mounts);
        if (claudeFixture) process["env"]!.AsArray().Add("CCCAGE_CLAUDE_FIXTURE=1");
        mounts.Add(JsonNode.Parse("""
            {"destination":"/tmp","type":"bind","source":"@DIRECTORY@/scratch","options":["bind","private","nosuid","nodev","noexec"]}
            """));
        mounts.Add(JsonNode.Parse("""
            {"destination":"/dev/shm","type":"tmpfs","source":"tmpfs","options":["nosuid","nodev","noexec","size=96m","mode=1777"]}
            """));
        mounts.Add(JsonNode.Parse("""
            {"destination":"/profile","type":"bind","source":"@PROFILE@","options":["bind","private","nosuid","nodev","noexec"]}
            """));
        foreach (var (destination, source) in new[]
        {
            ("/gate", "gate"), ("/browser-session", "browser-session"), ("/usr/lib/firefox/distribution/policies.json", "policies.json")
        })
        {
            mounts.Add(JsonNode.Parse($$"""
                {"destination":"{{destination}}","type":"bind","source":"@DIRECTORY@/{{source}}","options":["bind","private","ro","nosuid","nodev"]}
                """));
        }

        var linux = config["linux"]!;
        linux["cgroupsPath"] = "@SCOPE@";
        var network = linux["namespaces"]!.AsArray().Single(entry => entry?["type"]?.GetValue<string>() == "network")!;
        network["path"] = "@DIRECTORY@/network";
        var rules = linux["seccomp"]!["syscalls"]!.AsArray();
        AllowBusinessSockets(rules, dns: true);
        rules.Add(JsonNode.Parse("""
            {"names":["accept","accept4","listen","getpeername","getsockopt","recvmmsg","sendmmsg",
                "chdir","fchdir","getcwd","umask","uname","gettimeofday","getrusage","times","sysinfo",
                "pread64","pwrite64","preadv","pwritev","preadv2","pwritev2","ftruncate","truncate",
                "mremap","mincore","msync","membarrier","memfd_create","mlock","munlock",
                "vfork","pipe","pipe2","pselect6","select","kill","getpgid","setpgid","getpgrp","setsid","getsid",
                "waitid","mkdir","mkdirat","rmdir","unlink","unlinkat","rename","renameat","renameat2",
                "link","linkat","symlink","symlinkat","fchmod","fchmodat","chmod","utimensat","statfs",
                "fsync","fdatasync","flock","fallocate","fadvise64","getxattr","fgetxattr","listxattr","fstatfs",
                "epoll_create","epoll_create1","epoll_ctl","epoll_wait","epoll_pwait","epoll_pwait2","eventfd2",
                "inotify_init1","inotify_add_watch","inotify_rm_watch","sched_getparam","sched_getscheduler",
                "sched_get_priority_min","sched_get_priority_max","getpriority","setpriority","sigaltstack",
                "setitimer","getitimer","timerfd_create","timerfd_settime","timerfd_gettime","signalfd4","capget"],
                "action":"SCMP_ACT_ALLOW"}
            """));
        rules.Add(JsonNode.Parse("""
            {"names":["clone"],"action":"SCMP_ACT_ALLOW","args":[{"index":0,"value":2114060416,"valueTwo":0,"op":"SCMP_CMP_MASKED_EQ"}]}
            """));
        rules.Add(JsonNode.Parse("""{"names":["clone3"],"action":"SCMP_ACT_ERRNO","errnoRet":38}"""));
        rules.Add(JsonNode.Parse("""
            {"names":["setuid","setgid"],"action":"SCMP_ACT_ALLOW","args":[{"index":0,"value":20001,"op":"SCMP_CMP_EQ"}]}
            """));
        // Firefox retries without SPEC_ALLOW on EINVAL. Keep the process's existing speculation mitigation.
        rules.Add(JsonNode.Parse("""
            {"names":["seccomp"],"action":"SCMP_ACT_ERRNO","errnoRet":22,"args":[
                {"index":0,"value":1,"op":"SCMP_CMP_EQ"},{"index":1,"value":5,"op":"SCMP_CMP_EQ"}]}
            """));
        rules.Add(JsonNode.Parse("""
            {"names":["seccomp"],"action":"SCMP_ACT_ALLOW","args":[{"index":0,"value":1,"op":"SCMP_CMP_EQ"},
                {"index":1,"value":4294967278,"valueTwo":0,"op":"SCMP_CMP_MASKED_EQ"}]}
            """));
        foreach (int type in new[] { 1, 2, 5 })
        {
            rules.Add(JsonNode.Parse($$"""
                {"names":["socket","socketpair"],"action":"SCMP_ACT_ALLOW","args":[
                    {"index":0,"value":1,"op":"SCMP_CMP_EQ"},
                    {"index":1,"value":15,"valueTwo":{{type}},"op":"SCMP_CMP_MASKED_EQ"},
                    {"index":2,"value":0,"op":"SCMP_CMP_EQ"}]}
                """));
        }
        foreach (int request in new[] { 0x541b, 0x5421, 0x5401, 0x8913, 0x8915, 0x8927 })
        {
            rules.Add(JsonNode.Parse($$"""
                {"names":["ioctl"],"action":"SCMP_ACT_ALLOW","args":[{"index":1,"value":{{request}},"op":"SCMP_CMP_EQ"}]}
                """));
        }
        return config;
    }

    internal sealed class BrowserRelay : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Task diagnostics;
        private readonly TaskCompletionSource<bool> attested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal BrowserRelay(Process process)
        {
            this.process = process;
            Input = process.StandardInput.BaseStream;
            Output = process.StandardOutput.BaseStream;
            diagnostics = ObserveAsync();
        }

        internal Stream Input { get; }
        internal Stream Output { get; }
        internal Task<bool> Attested => attested.Task;

        private async Task ObserveAsync()
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    if (line == BrowserAttested) attested.TrySetResult(true);
                    if (line == BrowserAttested || line.StartsWith("P307_ATTESTATION_FAILED phase=", StringComparison.Ordinal)
                        || line is "P307_BROWSER_EXIT graceful=0" or "P307_BROWSER_EXIT graceful=1" or "P307_SCOPE_EMPTY"
                            or "P308_BROWSER_HANDOFF")
                    {
                        Console.WriteLine(line);
                    }
                }
            }
            finally { attested.TrySetResult(false); }
        }

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                await Input.DisposeAsync();
                await Output.DisposeAsync();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    throw;
                }
                finally { await diagnostics; }
            }
        }
    }
}
