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

if (OperatingSystem.IsWindows()
    && args is ["test-wsl", ("prepare" or "provision" or "verify") and var operation])
{
    return await WslTestDistribution.RunAsync(operation);
}

Console.Error.WriteLine("Run CCCageWSL.Host [status|serve-management|test-wsl (prepare|provision|verify)].");
return 2;
