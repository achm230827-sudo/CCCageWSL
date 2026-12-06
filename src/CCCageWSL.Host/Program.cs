using CCCageWSL.Host;

if (args is [] or ["status"])
{
    Console.WriteLine("CCCageWSL.Host prototype ready. Business egress unavailable.");
    return 0;
}

if (args is ["serve-management"] && OperatingSystem.IsWindows())
{
    return await ManagementChannel.RunAsync();
}

if (args is ["import-proxy-nodes", "file", var yamlPath])
{
    return ProxyImportCommand.Run(yamlPath);
}

if (args is ["import-proxy-nodes", "subscription"])
{
    return ProxyImportCommand.Run(localPath: null);
}

if (OperatingSystem.IsWindows()
    && args is ["test-wsl", ("prepare" or "provision" or "verify" or "start" or "start-offline" or "stop") and var operation])
{
    return await WslTestDistribution.RunAsync(operation);
}

if (OperatingSystem.IsWindows()
    && args is ["test-wsl", "start", ("namespace" or "identity" or "handles" or "channels") and var check])
{
    return await WslTestDistribution.RunAsync("start", check);
}

if (OperatingSystem.IsWindows() && args is ["test-wsl", "browser-prepare"])
{
    return await WslTestDistribution.PrepareBrowserAsync();
}

if (OperatingSystem.IsWindows() && args is ["test-wsl", "claude-prepare"])
{
    return await WslTestDistribution.PrepareClaudeAsync();
}

if (OperatingSystem.IsWindows() && args is ["test-wsl", "start-offline", "namespace"])
{
    return await WslTestDistribution.RunAsync("start-offline", "namespace");
}

if (OperatingSystem.IsWindows() && args is ["test-wsl", "project", ("create" or "start" or "probe") and var projectAction, var projectId])
{
    return await WslTestDistribution.RunProjectAsync(projectAction, projectId);
}

if (OperatingSystem.IsWindows() && args is ["test-wsl", "project", ("import" or "export") and var transfer, var selection, var archive])
{
    return await WslTestDistribution.RunProjectAsync(transfer, selection, archive);
}

if (OperatingSystem.IsWindows()
    && args is ["test-control-wsl", ("provision" or "verify" or "start" or "start-online" or "sample" or "stop") and var control])
{
    return await WslTestDistribution.RunControlAsync(control);
}

Console.Error.WriteLine("Run CCCageWSL.Host [status|serve-management|import-proxy-nodes (file <path>|subscription)|test-wsl (prepare|provision|verify|start|start-offline|stop|project (create|start|probe) <id>|project (import|export) <id> <archive.tar>)|test-control-wsl (provision|verify|start|start-online|sample|stop)].");
return 2;
