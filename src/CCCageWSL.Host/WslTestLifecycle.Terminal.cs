using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    internal sealed record TerminalRelay(Process Launcher, Task<string> Diagnostics) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using (Launcher)
            {
                // EOF and a closed reply pipe let the trusted Linux broker retire its scope.
                Launcher.StandardInput.Close();
                Launcher.StandardOutput.Close();
                try
                {
                    await Launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                }
                catch (TimeoutException)
                {
                    if (!Launcher.HasExited)
                    {
                        Launcher.Kill();
                    }
                    throw;
                }
                var diagnostic = await Diagnostics;
                if (!string.IsNullOrWhiteSpace(diagnostic))
                {
                    Console.Error.Write(diagnostic);
                }
            }
        }
    }

    internal async Task<TerminalRelay> StartTerminalAsync(WorkbenchRun run, Guid ticket, TerminalFrame initialSize,
        CancellationToken cancellation, bool includeProxyProbe, bool includePreviewProbe, Guid? claudeFixture)
    {
        Guid generation = run.Generation;
        if (ticket == Guid.Empty || initialSize.Kind != TerminalFrameKind.Resize
            || !run.IsAlive || !HasGeneration(generation) || !await IsVerifiedRunningAsync())
        {
            throw new SecurityException("The terminal requires a verified, active product generation.");
        }
        cancellation.ThrowIfCancellationRequested();
        var package = BuildTerminalPackage(run.Project.Kind, includeProxyProbe, includePreviewProbe, run.ClaudeBuild is not null,
            claudeFixture is not null);
        string detail = run.Project.Kind switch
        {
            WorkbenchProjectKind.Linux => run.Project.LinuxId!,
            WorkbenchProjectKind.Windows => run.Share!.Ticket.ToString("N"),
            _ => "-"
        };
        string script = (run.Project.Kind == WorkbenchProjectKind.Linux ? ReadScript("P201.storage.sh") + "\n" : "")
            + ReadScript("P308.storage.sh") + "\n" + ReadWorkbenchAttachment("P304.terminal.sh");
        var launcher = WslHost.StartGuard(name, script,
            [resourceId.ToString("D"), generation.ToString("N"), ticket.ToString("N"),
                package.Data.Length.ToString(CultureInfo.InvariantCulture), run.Project.Kind.ToString(), detail,
                run.ClaudeBuild ?? "-", claudeFixture?.ToString("N") ?? "-"]);
        var relay = new TerminalRelay(launcher, launcher.StandardError.ReadToEndAsync());
        try
        {
            var input = launcher.StandardInput.BaseStream;
            await input.WriteAsync(package.Data, cancellation);
            await input.FlushAsync(cancellation);
            var output = launcher.StandardOutput.BaseStream;
            if ((await TerminalProtocol.ReadAsync(output, cancellation))?.Kind != TerminalFrameKind.BrokerReady)
            {
                throw new SecurityException("The Linux terminal broker did not create the private PTY.");
            }
            await TerminalProtocol.WriteAsync(input, initialSize.Kind, initialSize.Payload, cancellation);
            await input.FlushAsync(cancellation);
            var ready = await TerminalProtocol.ReadAsync(output, cancellation);
            if (ready?.Kind != TerminalFrameKind.Ready || launcher.HasExited || !run.IsAlive || !HasGeneration(generation))
            {
                throw new SecurityException("The Linux terminal guard did not attest the private PTY.");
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

    private Package BuildTerminalPackage(WorkbenchProjectKind storage, bool includeProxyProbe, bool includePreviewProbe,
        bool claude, bool claudeFixture)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            var checksums = new StringBuilder();
            void Bundle(string fixture, string executable, string asName)
            {
                string digest = WriteExecutable(writer, Path.Combine(repository, ".artifacts", fixture, executable), asName);
                checksums.Append(digest).Append("  ").Append(asName).Append('\n');
            }
            Bundle("P3-04", "broker", "broker");
            Bundle("P1-04", "gate", "gate");
            if (includeProxyProbe) Bundle("P3-05", "probe", "proxy-probe");
            if (includePreviewProbe) Bundle("P3-07", "preview", "preview-probe");
            if (claude)
            {
                Bundle("P3-08", "open", "cccage-claude-open");
                if (claudeFixture) Bundle("P3-08", "oauth-fixture", "p308-oauth-fixture");
                using var entry = new MemoryStream(Encoding.UTF8.GetBytes(ReadScript("P308.claude.sh")));
                WriteEntry(writer, "claude", entry, executable: true);
            }
            using var manifest = new MemoryStream(Encoding.ASCII.GetBytes(checksums.ToString()));
            WriteEntry(writer, "checksums", manifest, executable: false);
            using var baseline = OpenResource("P104.config.json");
            var config = JsonNode.Parse(baseline) ?? throw new InvalidDataException("The product isolation template is absent.");
            config["hostname"] = "cccage-terminal";
            config["process"]!["cwd"] = "/tmp";
            config["process"]!["args"] = new JsonArray("/gate", "@NET@", "@MNT@", "@PID@", "@IPC@", "terminal", "@STORAGE@",
                "@ATTACHED@", "@PROJECT_INODE@");
            if (storage == WorkbenchProjectKind.Linux) MountProject(config, setProcess: false);
            if (storage == WorkbenchProjectKind.Windows)
            {
                MountShare(config);
                AllowProjectFiles(config);
            }
            var mounts = config["mounts"]!.AsArray();
            mounts.Add(JsonNode.Parse("""
                {"destination":"/dev/pts","type":"bind","source":"@DIRECTORY@/pts","options":["bind","private","nosuid","noexec"]}
                """));
            mounts.Add(JsonNode.Parse("""
                {"destination":"/tmp","type":"tmpfs","source":"tmpfs","options":["nosuid","nodev","noexec","size=8m","mode=700","uid=20001","gid=20001"]}
                """));
            if (claude)
            {
                var args = config["process"]!["args"]!.AsArray();
                args[5] = "terminal-claude";
                args.Add("@CLAUDE_INODE@");
                mounts.Add(JsonNode.Parse("""
                    {"destination":"/claude","type":"bind","source":"@CLAUDE_PROFILE@","options":["bind","private","nosuid","nodev","noexec"]}
                    """));
                mounts.Add(JsonNode.Parse("""
                    {"destination":"/claude-runtime","type":"bind","source":"@CLAUDE_RUNTIME@","options":["bind","private","ro","nosuid","nodev"]}
                    """));
                AddClaudeHandoffMount(mounts);
            }
            var linux = config["linux"]!;
            linux["cgroupsPath"] = "@SCOPE@";
            var network = linux["namespaces"]!.AsArray().Single(entry => entry?["type"]?.GetValue<string>() == "network")!;
            network["path"] = "@DIRECTORY@/network";
            var rules = linux["seccomp"]!["syscalls"]!.AsArray();
            rules.Add(JsonNode.Parse("""
                {"names":["chdir","getcwd","umask","uname","gettimeofday","getrusage","pread64","vfork","pipe","pipe2",
                    "pselect6","select","kill","getpgid","setpgid","getpgrp","setsid","getsid","mkdir","mkdirat","rmdir","unlink","unlinkat",
                    "fchmod","chmod","fchmodat","utimensat","statfs","sysinfo","mremap"],"action":"SCMP_ACT_ALLOW"}
                """));
            AllowBusinessSockets(rules, dns: true);
            rules.Add(JsonNode.Parse("""
                {"names":["listen","accept","accept4","getpeername","getsockopt"],"action":"SCMP_ACT_ALLOW"}
                """));
            if (claude) AddClaudeRuntimeRules(rules);
            rules.Add(JsonNode.Parse("""
                {"names":["clone"],"action":"SCMP_ACT_ALLOW","args":[{"index":0,"value":2114060416,"valueTwo":0,"op":"SCMP_CMP_MASKED_EQ"}]}
                """));
            // Permit termios, job control and reading the size of this PTY only.
            foreach (int request in new[] { 0x5401, 0x5402, 0x5403, 0x5404, 0x540f, 0x5410, 0x5413, 0x541b, 0x5429 })
            {
                rules.Add(JsonNode.Parse($$"""
                    {"names":["ioctl"],"action":"SCMP_ACT_ALLOW","args":[{"index":1,"value":{{request}},"op":"SCMP_CMP_EQ"}]}
                    """));
            }
            rules.Add(JsonNode.Parse("""
                {"names":["ioctl"],"action":"SCMP_ACT_ALLOW","args":[{"index":1,"value":21518,"op":"SCMP_CMP_EQ"},
                    {"index":2,"value":0,"op":"SCMP_CMP_EQ"}]}
                """));
            using var rendered = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config));
            WriteEntry(writer, "config.template", rendered, executable: false);
        }
        return new Package(tar.ToArray(), []);
    }

    private static void AddClaudeHandoffMount(JsonArray mounts) => mounts.Add(JsonNode.Parse("""
        {"destination":"/claude-login","type":"bind","source":"@CLAUDE_HANDOFF@","options":["bind","private","ro","nosuid","nodev","noexec"]}
        """));

    private static void AddClaudeRuntimeRules(JsonArray rules)
    {
        rules.Add(JsonNode.Parse("""
            {"names":["epoll_create","epoll_create1","epoll_ctl","epoll_wait","epoll_pwait","epoll_pwait2","eventfd2",
                "timerfd_create","timerfd_settime","timerfd_gettime","signalfd4","membarrier","memfd_create","mincore",
                "msync","ftruncate","pwrite64","preadv","pwritev","fallocate","rename","renameat","renameat2","flock",
                "fsync","fdatasync","readlinkat","waitid","getpriority","getxattr","fgetxattr","listxattr","times","capget",
                "inotify_init1","inotify_add_watch","inotify_rm_watch","sendmmsg","recvmmsg","sched_getparam",
                "sched_getscheduler","pidfd_open"],"action":"SCMP_ACT_ALLOW"}
            """));
        rules.Add(JsonNode.Parse("""{"names":["clone3"],"action":"SCMP_ACT_ERRNO","errnoRet":38}"""));
        // Anonymous child I/O only. The authorized terminal still cannot open a named Unix socket.
        rules.Add(JsonNode.Parse("""
            {"names":["socketpair"],"action":"SCMP_ACT_ALLOW","args":[
              {"index":0,"value":1,"op":"SCMP_CMP_EQ"},
              {"index":1,"value":15,"valueTwo":1,"op":"SCMP_CMP_MASKED_EQ"},
              {"index":2,"value":0,"op":"SCMP_CMP_EQ"}]}
            """));
        // Bun can specify IPPROTO_TCP explicitly. The namespace and the TCP socket type remain the same.
        foreach (int family in new[] { 2, 10 })
        {
            rules.Add(JsonNode.Parse($$"""
                {"names":["socket"],"action":"SCMP_ACT_ALLOW","args":[
                  {"index":0,"value":{{family}},"op":"SCMP_CMP_EQ"},
                  {"index":1,"value":15,"valueTwo":1,"op":"SCMP_CMP_MASKED_EQ"},
                  {"index":2,"value":6,"op":"SCMP_CMP_EQ"}]}
                """));
        }
    }
}
