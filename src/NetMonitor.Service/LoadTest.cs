using System.Diagnostics;

namespace NetMonitor.Service;

/// <summary>
/// Floods the aggregator with synthetic flows (real capture and the pipe stay off) and reports memory,
/// using a throwaway database so real history is untouched.
/// Usage: --loadtest [seconds=120] [eventsPerSecond=200000] [distinctHosts=20000]
/// </summary>
internal static class LoadTest
{
    public static int Run(string[] args)
    {
        var seconds = args.Length > 0 ? int.Parse(args[0]) : 120;
        var rate = args.Length > 1 ? int.Parse(args[1]) : 200_000;
        var hostCount = args.Length > 2 ? int.Parse(args[2]) : 20_000;

        var dataDir = Path.Combine(Path.GetTempPath(), "NetMonitor-loadtest");
        if (Directory.Exists(dataDir))
            Directory.Delete(dataDir, recursive: true);

        using var runtime = new ServiceRuntime(dataDir, resolveHostNames: false);
        runtime.Start(capture: false, servePipe: false);

        var pids = Process.GetProcesses().Select(p => p.Id).Where(id => id > 4).Take(300).ToArray();
        var random = new Random(42);
        var hosts = new uint[hostCount];
        for (var i = 0; i < hosts.Length; i++)
            hosts[i] = (uint)random.Next(0x0B000000, int.MaxValue) | 0x01000000;

        var aggregator = runtime.Engine.Aggregator;
        var clock = Stopwatch.StartNew();
        long sent = 0;
        var generator = new Thread(() =>
        {
            var rng = new Random(7);
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                var target = (long)(clock.Elapsed.TotalSeconds * rate);
                while (sent < target)
                {
                    // 20% of events: one peer-to-peer style app spraying all hosts; the rest: each app talks to ~100 hosts.
                    int pid, host;
                    if (rng.Next(5) == 0)
                    {
                        pid = pids[0];
                        host = rng.Next(hosts.Length);
                    }
                    else
                    {
                        var app = rng.Next(1, pids.Length);
                        pid = pids[app];
                        host = (app * 67 + rng.Next(100)) % hosts.Length;
                    }
                    aggregator.AddV4(pid, hosts[host], 443, (ushort)(50000 + host % 1000), 6, 1400, (sent & 1) == 0);
                    sent++;
                }
                Thread.Sleep(1);
            }
        }) { IsBackground = true, Name = "Load generator" };
        generator.Start();

        Console.WriteLine($"Load test: {seconds}s, {rate:N0} events/s, {pids.Length} processes, {hostCount:N0} hosts");
        Console.WriteLine("elapsed  events/s     working set  private  GC heap");

        var self = Process.GetCurrentProcess();
        double peakWorkingSet = 0, peakPrivate = 0;
        long lastSent = 0;
        var lastTime = 0.0;
        while (generator.IsAlive)
        {
            Thread.Sleep(5000);
            self.Refresh();
            var workingSet = self.WorkingSet64 / 1048576.0;
            var privateBytes = self.PrivateMemorySize64 / 1048576.0;
            peakWorkingSet = Math.Max(peakWorkingSet, workingSet);
            peakPrivate = Math.Max(peakPrivate, privateBytes);
            var now = clock.Elapsed.TotalSeconds;
            var eventsPerSecond = (sent - lastSent) / (now - lastTime);
            lastSent = sent;
            lastTime = now;
            Console.WriteLine($"{now,6:0}s  {eventsPerSecond,10:N0}  {workingSet,9:0.0} MB  {privateBytes,5:0.0} MB  {GC.GetTotalMemory(false) / 1048576.0,5:0.0} MB");
        }

        Console.WriteLine($"Peak working set {peakWorkingSet:0.0} MB, peak private {peakPrivate:0.0} MB, total events {sent:N0}, CPU {self.TotalProcessorTime.TotalSeconds:0.0}s");
        return 0;
    }
}
