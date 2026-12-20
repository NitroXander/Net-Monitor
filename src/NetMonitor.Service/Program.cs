using NetMonitor.Service;

switch (args.FirstOrDefault()?.ToLowerInvariant())
{
    case "--install":
        return Installer.Install();
    case "--uninstall":
        return Installer.Uninstall();
    case "--console":
        return RunConsole();
    case "--loadtest":
        return LoadTest.Run(args.Skip(1).ToArray());
    case "--selftest-firewall":
        return SelfTest.Firewall();
    default:
        return WindowsService.TryRun() ? 0 : RunConsole();
}

static int RunConsole()
{
    Log.Init(ServiceRuntime.DataDirectory);
    using var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Set();
    };

    using (var runtime = new ServiceRuntime())
    {
        runtime.Start();
        Console.WriteLine("NetMonitor service running in console mode. Press Ctrl+C to stop.");
        stop.Wait();
    }
    return 0;
}
