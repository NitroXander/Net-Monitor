using NetMonitor.Service.Firewall;

namespace NetMonitor.Service;

/// <summary>Exercises firewall blocking against a throwaway copy of ping.exe, never a real application.</summary>
internal static class SelfTest
{
    public static int Firewall()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NetMonitor-selftest");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "nm-firewall-test.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe, overwrite: true);

        var results = new List<(string Step, bool Ok)>();
        try
        {
            results.Add(("initially not blocked", !FirewallManager.HasRules(exe)));
            FirewallManager.SetBlocked(exe, true);
            results.Add(("blocked after SetBlocked(true)", FirewallManager.HasRules(exe)));
            FirewallManager.SetBlocked(exe, true);
            results.Add(("blocking twice is idempotent", FirewallManager.HasRules(exe)));
            FirewallManager.SetMode(exe, Core.AppModes.LocalOnly);
            results.Add(("local network only creates rules", FirewallManager.HasRules(exe)));
            FirewallManager.SetMode(exe, Core.AppModes.BlockInbound);
            results.Add(("inbound-only block creates a rule", FirewallManager.HasRules(exe)));
            FirewallManager.SetMode(exe, Core.AppModes.BlockOutbound);
            results.Add(("outbound-only block creates a rule", FirewallManager.HasRules(exe)));
            FirewallManager.SetBlocked(exe, false);
            results.Add(("unblocked after SetBlocked(false)", !FirewallManager.HasRules(exe)));
        }
        catch (Exception ex)
        {
            results.Add(($"exception: {ex.Message}", false));
        }
        finally
        {
            try
            {
                FirewallManager.SetBlocked(exe, false);
                File.Delete(exe);
            }
            catch (Exception)
            {
            }
        }

        foreach (var (step, ok) in results)
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {step}");
        var passed = results.All(r => r.Ok);
        Directory.CreateDirectory(ServiceRuntime.DataDirectory);
        File.WriteAllText(Path.Combine(ServiceRuntime.DataDirectory, "selftest-firewall.txt"),
            string.Join(Environment.NewLine, results.Select(r => $"{(r.Ok ? "PASS" : "FAIL")}  {r.Step}")));
        return passed ? 0 : 1;
    }
}
