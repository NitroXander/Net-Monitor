using System.Buffers.Binary;
using System.Net;
using NetMonitor.Shared;

namespace NetMonitor.Linux;

internal static class SelfTest
{
    private static int _count;

    public static int Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netmonitor-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tcp = new byte[40];
            tcp[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(2), 40);
            tcp[9] = 6;
            IPAddress.Parse("192.168.1.2").GetAddressBytes().CopyTo(tcp, 12);
            IPAddress.Parse("1.1.1.1").GetAddressBytes().CopyTo(tcp, 16);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(20), 12345);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(22), 443);
            tcp[32] = 0x50;
            Check(Packets.TryParse(tcp, tcp.Length, out var p) && p.SourcePort == 12345 && p.DestinationPort == 443 && p.Length == 40, "IPv4 TCP parsing");
            Check(!Packets.TryParse(tcp.AsSpan(0, 10), 10, out _), "Truncated packet rejection");

            var udp6 = new byte[48];
            udp6[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(udp6.AsSpan(4), 8);
            udp6[6] = 17;
            IPAddress.Parse("2001:db8::1").GetAddressBytes().CopyTo(udp6, 8);
            IPAddress.Parse("2001:db8::2").GetAddressBytes().CopyTo(udp6, 24);
            BinaryPrimitives.WriteUInt16BigEndian(udp6.AsSpan(40), 53);
            BinaryPrimitives.WriteUInt16BigEndian(udp6.AsSpan(42), 5353);
            Check(Packets.TryParse(udp6, udp6.Length, out var p6) && p6.Protocol == 17 && p6.DestinationPort == 5353, "IPv6 UDP parsing");

            var socket = ProcessScanner.ParseSocket("0: 0100007F:1F90 01010101:01BB 01 00000000:00000000 00:00000000 00000000 1000 0 4242 1", 6);
            Check(socket is not null && socket.Local.ToString() == "127.0.0.1" && socket.LocalPort == 8080 && socket.RemotePort == 443 && socket.Inode == 4242, "Linux socket table parsing");

            var dns = new List<byte> { 0, 1, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0 };
            dns.AddRange([7, .. "example"u8, 3, .. "com"u8, 0, 0, 1, 0, 1]);
            dns.AddRange([0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 93, 184, 216, 34]);
            var answers = Packets.ParseDns(dns.ToArray());
            Check(answers.Count == 1 && answers[0] == ("93.184.216.34", "example.com"), "DNS response parsing");

            var policy = new Policy();
            LinuxPlatform.SetMode(policy, "/usr/bin/test", NetMonitor.Core.AppModes.LocalOnly);
            Check(policy.Evaluate("/usr/bin/test", false, IPAddress.Parse("192.168.1.1")) == Policy.Decision.Allow, "Local-only permits LAN");
            Check(policy.Evaluate("/usr/bin/test", false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Block, "Local-only blocks Internet");
            LinuxPlatform.SetMode(policy, "/usr/bin/test", NetMonitor.Core.AppModes.BlockInbound);
            Check(policy.Evaluate("/usr/bin/test", true, IPAddress.Parse("192.168.1.1")) == Policy.Decision.Block, "Inbound blocking");
            Check(policy.Evaluate("/usr/bin/test", false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Allow, "Inbound blocking permits outbound");
            LinuxPlatform.SetMode(policy, "/usr/bin/test", NetMonitor.Core.AppModes.BlockOutbound);
            Check(policy.Evaluate("/usr/bin/test", false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Block, "Outbound blocking");
            Check(policy.Evaluate("/usr/bin/test", true, IPAddress.Loopback) == Policy.Decision.Allow, "Loopback remains available");
            var rules = Firewall.BuildRules(policy);
            Check(rules.Contains("queue num 42107") && !rules.Contains("bypass") && !rules.Contains("flush ruleset"), "Isolated fail-closed nftables rules");
            var monitoring = Firewall.BuildRules(new Policy());
            Check(monitoring.Contains("ct state new queue num 42107 bypass"), "Fail-open attribution rules");
            var verdict = Firewall.VerdictMessage(7, true);
            Check(BinaryPrimitives.ReadUInt16LittleEndian(verdict.AsSpan(6)) == 1 &&
                  BinaryPrimitives.ReadUInt32BigEndian(verdict.AsSpan(28)) == 7, "NFQUEUE verdict request");
            policy.Countries["XX"] = new CountryRanges(["203.0.113.0-203.0.113.255", "2001:db8::-2001:db8::ffff"]);
            Check(policy.Evaluate(null, false, IPAddress.Parse("203.0.113.8")) == Policy.Decision.Block, "Country IPv4 blocking");
            Check(policy.Evaluate(null, false, IPAddress.Parse("2001:db8::1")) == Policy.Decision.Block, "Country IPv6 blocking");
            Check(policy.Evaluate(null, false, IPAddress.Parse("203.0.114.1")) == Policy.Decision.Allow, "Country range boundaries");
            policy.Countries.Clear();
            policy.Enabled = false;
            Check(policy.Evaluate("/usr/bin/test", false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Allow, "Disabled firewall");
            policy.Enabled = true;
            policy.AskToConnect = true;
            Check(policy.Evaluate("/home/user/new", false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Ask, "Ask before connecting");
            policy.BlockAll = true;
            Check(policy.Evaluate(null, false, IPAddress.Parse("8.8.8.8")) == Policy.Decision.Block, "Block all");

            Directory.CreateDirectory(dir);
            using (var store = new NetMonitor.Service.Storage.UsageStore(Path.Combine(dir, "netmonitor.db")))
            {
                var now = NetUtil.Now;
                var minute = now / 60;
                var app = store.InsertApp(new NetMonitor.Service.Monitoring.AppIdentity("/usr/bin/test", "test", "/usr/bin/test"), now);
                var host = store.InsertHost("1.1.1.1");
                store.SetHostDomain(host, "one.one.one.one");
                store.SetHostCountry(host, "AU");
                store.WriteUsage(minute, new() { [(app, host)] = new NetMonitor.Service.Capture.Counter { In = 100, Out = 20 } });
                Check(store.AppUsage(minute * 60, minute * 60 + 60).Single().In == 100, "Usage aggregation");
                Check(store.MapUsage(minute * 60, minute * 60 + 60, null).Single().Country == "AU", "Map aggregation");
                Check(store.Series(minute * 60, minute * 60 + 60, 60, "/usr/bin/test").Single().Out == 20, "History series");
                store.SetMode("/usr/bin/test", NetMonitor.Core.AppModes.Block);
                store.SetTemp("/usr/bin/test", now - 1, NetMonitor.Core.AppModes.Allow);
                Check(store.ExpiredTemps(now, false).Count == 1, "Temporary rule expiration");
                store.SetRateLimit("/usr/bin/test", true, 80000);
                Check(store.RateLimits().Single().Bits == 80000, "Persistent rate limits");
                store.AddAlert(NetMonitor.Core.AlertKinds.NewApp, "Test alert", "", null);
                Check(store.Alerts(0).Count == 1, "Alert storage");
                store.SetIncognito("/usr/bin/test", true);
                Check(store.AppUsage(minute * 60, minute * 60 + 60).Count == 0, "Incognito removes history");
            }

            Check(IpcServer.ReadOnly.Contains(NetMonitor.Core.Ops.Live) && !IpcServer.ReadOnly.Contains(NetMonitor.Core.Ops.SetSettings) &&
                  !IpcServer.ReadOnly.Contains(NetMonitor.Core.Ops.ApplyUpdate), "IPC operation classification");
            var time = DateTimeOffset.UtcNow;
            Check(!Updates.IsDue("never", null, time) && Updates.IsDue("daily", time.AddDays(-1), time) &&
                  !Updates.IsDue("weekly", time.AddDays(-1), time) && Updates.IsDue("monthly", time.AddMonths(-1), time), "Update schedule");
            Check(Updates.Parse("{\"tag_name\":\"v9.0.0\"}", "0.1.2").Available, "Update version comparison");
            Console.WriteLine($"Passed {_count} tests.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Test failed: " + name);
        _count++;
        Console.WriteLine("PASS " + name);
    }
}
