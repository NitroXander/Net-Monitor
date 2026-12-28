using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using NetMonitor.App;
using NetMonitor.App.Infrastructure;
using NetMonitor.App.Views;
using NetMonitor.Core;
using W = System.Windows;
using C = System.Windows.Controls;

internal static class Program
{
    private static string output = "";
    private static readonly List<string> failures = [];
    private static readonly ConcurrentQueue<Request> requests = new();
    private static readonly object gate = new();
    private static ServiceSettings settings = new() { DailyLimitMb = 2048, MonthlyLimitMb = 51200 };
    private static FirewallState firewall = new() { Profiles = ["Home", "Work"], ActiveProfile = "Home", Network = "Home Wi-Fi" };
    private static readonly long started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static List<AppInfo> apps = [];
    private static string? externalSocket;

    [STAThread]
    public static int Main(string[] args)
    {
        output = Path.GetFullPath(args.Length > 0 ? args[0] : "artifacts/linux-ui");
        Directory.CreateDirectory(output);
        var temp = Path.Combine(Path.GetTempPath(), "nm-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        Environment.SetEnvironmentVariable("NETMONITOR_CONFIG_DIR", temp);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", temp);

        var watchdog = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMinutes(3));
            Console.Error.WriteLine("UI tests timed out.");
            Environment.Exit(2);
        }) { IsBackground = true };
        watchdog.Start();

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine(e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            lock (failures) failures.Add("Unobserved task: " + e.Exception);
            e.SetObserved();
        };

        Socket? server = null;
        try
        {
            var index = Array.IndexOf(args, "--socket");
            if (index >= 0 && index + 1 < args.Length)
                externalSocket = args[index + 1];

            var names = new[] { "Firefox", "Chromium", "Thunderbird", "Spotify", "Updater" };
            for (int i = 0; i < names.Length; i++)
            {
                var path = Path.Combine(temp, names[i].ToLowerInvariant());
                File.WriteAllText(path, "");
                apps.Add(new AppInfo { Key = path, Name = names[i], Path = path, FirstSeen = started - 86400,
                    Mode = i == 4 ? AppModes.Block : AppModes.Allow, Blocked = i == 4 });
            }
            apps.Add(new AppInfo { Key = "system", Name = "System", FirstSeen = started - 86400 });

            if (externalSocket != null) ServiceClient.SocketPath = externalSocket;
            else
            {
                var socketPath = Path.Combine(temp, "s.sock");
                server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                server.Bind(new UnixDomainSocketEndPoint(socketPath));
                server.Listen(64);
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        try
                        {
                            var client = await server.AcceptAsync();
                            _ = Task.Run(() => Serve(client));
                        }
                        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                    }
                });
                ServiceClient.SocketPath = socketPath;
            }

            AppBuilder.Configure<NetMonitor.CrossPlatform.AvaloniaApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .WithInterFont()
                .SetupWithoutStarting();

            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                lock (failures) failures.Add("Dispatcher: " + e.Exception);
                Console.Error.WriteLine(e.Exception);
                e.Handled = true;
            };

            var app = new App();
            app.InitializeComponent();
            ThemeManager.Load();
            App.Live.Start();

            MainWindow? main = null;
            Run("main window", () =>
            {
                main = new MainWindow { Width = 1280, Height = 800 };
                main.Show();
                Pump(1200);
            });
            if (main == null) return Finish();

            var m = main;
            Run("service connection", () => Assert(App.Live.Connected, "The UI did not connect to the service."));
            var tabs = new[] { m.NavTraffic, m.NavProtect, m.NavLog, m.NavScanner, m.NavHardware };
            var labels = new[] { "Traffic\nMonitor", "Firewall\nProtect", "Log\nAnalysis", "Network\nScanner", "Hardware\nResources" };
            var files = new[] { "traffic-monitor", "firewall", "log-analysis", "network-scanner", "hardware" };
            for (int i = 0; i < tabs.Length; i++)
            {
                int tab = i;
                Run(files[i], () =>
                {
                    Click(tabs[tab]);
                    Pump(tab == 4 ? 1500 : 500);
                    Assert(tabs[tab].IsChecked == true, "Navigation did not select the tab.");
                    Assert((tabs[tab].Content as string) == labels[tab], "Unexpected navigation label.");
                    Assert(m.PageHost.Content is C.UserControl, "No page is displayed.");
                    Save(m, files[tab]);
                    if (Environment.GetEnvironmentVariable("NETMONITOR_DEBUG") == "1")
                    {
                        foreach (var t in Descendants(m).OfType<C.Primitives.ToggleButton>())
                        {
                            Console.WriteLine($"TOGGLE {t.Name} checked={t.IsChecked} template={t.ActiveTemplate?.Triggers.Count}");
                            if (t.ActiveTemplate != null)
                                foreach (var tr in t.ActiveTemplate.Triggers.OfType<W.Trigger>())
                                    Console.WriteLine($"  trigger {tr.Property}={tr.Value} actual={W.PropertyAccess.Get(t, tr.Property?.ToString() ?? "")}");
                            foreach (var b in Descendants(t).OfType<C.Border>())
                                Console.WriteLine($"  border {b.Name} {b.Background} color={(b.Background as W.Media.SolidColorBrush)?.Color} slots=" +
                                string.Join(",", b.Slots?.Select(kv => kv.Key.Name + ":" + string.Join("/", kv.Value.Priorities.Take(kv.Value.Count))) ?? []));
                        }
                    }
                });
            }

            Run("traffic views", () =>
            {
                m.ShowTab(0);
                Pump();
                var graph = (GraphView)m.PageHost.Content!;
                foreach (var (button, name) in new[] {
                    (graph.ModeUsage, "usage"), (graph.ModeMap, "map"),
                    (graph.ModeConnections, "connections"), (graph.ModeGraph, "traffic-monitor") })
                {
                    Click(button);
                    Pump(600);
                    Assert(button.IsChecked == true, name + " was not selected.");
                    Save(m, name);
                }
            });

            foreach (var page in new[] { "General", "Appearance", "Alerts", "Protect", "DataPlan", "Service", "Updates", "About" })
            {
                Run("settings " + page, () =>
                {
                    SettingsWindow.Show(m, page);
                    Pump(300);
                    var w = W.Application.Current.Windows.OfType<SettingsWindow>().Single();
                    Save(w, page == "DataPlan" ? "data-plan" : "settings-" + page.ToLowerInvariant());
                });
            }
            foreach (var w in W.Application.Current.Windows.OfType<SettingsWindow>().ToArray()) w.Close();

            foreach (var theme in new[] { AppTheme.Daylight, AppTheme.Light, AppTheme.Dark })
            {
                Run("theme " + theme, () =>
                {
                    ThemeManager.Apply(theme);
                    m.ShowTab(0);
                    Pump(400);
                    Assert(ThemeManager.Effective == theme, "Theme did not change.");
                    Save(m, "theme-" + theme.ToString().ToLowerInvariant());
                });
            }

            Run("menu", () =>
            {
                Click(m.MenuButton);
                Pump(300);
                Save(m, "menu");
            });

            Run("mini viewer", () =>
            {
                App.ShowMiniViewer();
                Pump(500);
                var mini = W.Application.Current.Windows.OfType<MiniViewer>().Single();
                Save(mini, "mini-viewer");
                mini.Close();
            });

            Run("notifications", () =>
            {
                App.Toasts.Show("New app", "Firefox accessed the network for the first time.", null,
                    new ToastAction("Allow", () => { }, Primary: true));
                Pump(1200);
                var toast = W.Application.Current.Windows.FirstOrDefault(w => w.GetType().Name == "ToastWindow");
                Assert(toast != null, "Notification window is missing.");
                Save(toast!, "notification");
                Assert(toast!.ActualHeight < 300, "Notification window did not size to its content.");
                App.Toasts.CloseAll();
            });

            Run("speed meter", () =>
            {
                TaskbarMeter.ShowMeter();
                Pump(500);
                var meter = W.Application.Current.Windows.OfType<TaskbarMeter>().Single();
                Save(meter, "speed-meter");
                meter.Close();
            });

            Run("blocked connections", () =>
            {
                var w = (W.Window)Activator.CreateInstance(typeof(BlockedWindow), nonPublic: true)!;
                w.Show();
                Pump(400);
                Save(w, "blocked");
                w.Close();
            });

            Run("icons", () =>
            {
                var assembly = typeof(App).Assembly;
                using var stream = assembly.GetManifestResourceStream("LinuxAssets/icons.json");
                Assert(stream != null, "Icon resources are missing.");
                using var doc = JsonDocument.Parse(stream!);
                Assert(doc.RootElement.EnumerateObject().Count() >= 53, "Icon set is incomplete.");
                foreach (var w in W.Application.Current.Windows)
                    foreach (var text in Descendants(w).OfType<C.TextBlock>())
                        foreach (var c in text.Text ?? "")
                            if (c >= '\uE000' && c <= '\uF8FF')
                                Assert(doc.RootElement.TryGetProperty(((int)c).ToString("X4"), out _), $"Missing icon {(int)c:X4}");
            });

            if (externalSocket == null)
            {
                Run("service requests", () =>
                {
                    foreach (var op in new[] { Ops.Live, Ops.Apps, Ops.Series, Ops.HostUsage, Ops.Alerts, Ops.Devices, Ops.Map, Ops.GetSettings })
                        Assert(requests.Any(r => r.Op == op), "The UI never requested " + op);
                });
            }

            Run("resize", () =>
            {
                m.Width = 980;
                m.Height = 600;
                Pump(500);
                Save(m, "minimum-size");
            });
            m.Close();
            Pump(200);
            return Finish();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            server?.Dispose();
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }
    }

    private static int Finish()
    {
        lock (failures)
        {
            Console.WriteLine(failures.Count == 0 ? "All UI tests passed." : $"{failures.Count} UI test failure(s).");
            foreach (var f in failures) Console.Error.WriteLine(f);
            return failures.Count == 0 ? 0 : 1;
        }
    }

    private static void Run(string name, Action action)
    {
        try
        {
            Console.WriteLine("RUN  " + name);
            action();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            lock (failures) failures.Add(name + ": " + ex);
            Console.Error.WriteLine("FAIL " + name + ": " + ex);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump(int ms = 200)
    {
        var end = Environment.TickCount64 + ms;
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
        } while (Environment.TickCount64 < end);
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<W.UIElement> Descendants(W.UIElement root)
    {
        yield return root;
        foreach (var c in root.VisualChildren.ToArray())
            foreach (var d in Descendants(c)) yield return d;
    }

    private static void Click(C.Primitives.ButtonBase button)
    {
        var w = W.Window.GetWindow(button) ?? throw new InvalidOperationException("Button is not in a window.");
        w.LayoutWindow();
        var p = button.TranslatePoint(new W.Point(button.RenderSize.Width / 2, button.RenderSize.Height / 2), w);
        var point = new Avalonia.Point(p.X, p.Y);
        w.Native.MouseMove(point);
        w.Native.MouseDown(point, Avalonia.Input.MouseButton.Left);
        w.Native.MouseUp(point, Avalonia.Input.MouseButton.Left);
        Pump(100);
    }

    private static void Save(W.Window w, string name)
    {
        w.LayoutWindow();
        Pump(100);
        using var frame = w.Native.CaptureRenderedFrame();
        Assert(frame != null, "No rendered frame for " + name);
        var path = Path.Combine(output, name + ".png");
        frame!.Save(path);
        if (Environment.GetEnvironmentVariable("NETMONITOR_DUMP_LAYOUT") == "1")
        {
            var lines = new List<string>();
            void Dump(W.UIElement e, int depth)
            {
                var f = e as W.FrameworkElement;
                var text = e is C.TextBlock tb ? " \"" + (tb.Text ?? "").Replace("\n", " ") + "\"" : "";
                lines.Add($"{new string(' ', depth * 2)}{e.GetType().Name} {f?.Name} layout={e.LayoutRect.X:0.#},{e.LayoutRect.Y:0.#},{e.LayoutRect.Width:0.#},{e.LayoutRect.Height:0.#} desired={e.DesiredSize} host={e.Host.Bounds} {e.Visibility} {f?.HorizontalAlignment}/{f?.VerticalAlignment}{text}");
                foreach (var c in e.VisualChildren) Dump(c, depth + 1);
            }
            Dump(w, 0);
            File.WriteAllLines(Path.Combine(output, name + ".layout.txt"), lines);
        }
        Assert(new FileInfo(path).Length > 500, "Rendered image is empty: " + name);
    }

    private static async Task Serve(Socket client)
    {
        try
        {
            using (client)
            await using (var stream = new NetworkStream(client))
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
                var line = await reader.ReadLineAsync();
                if (line == null) return;
                var request = JsonSerializer.Deserialize<Request>(line, ProtocolJson.Default.Request)!;
                requests.Enqueue(request);
                Response response;
                lock (gate) response = Respond(request);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, ProtocolJson.Default.Response) + "\n");
                await stream.WriteAsync(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    private static Response Respond(Request r)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hosts = new[] {
            ("www.google.com", "142.250.1.1", "US"), ("github.com", "140.82.1.1", "US"),
            ("www.bbc.co.uk", "151.101.1.1", "GB"), ("example.de", "93.184.1.1", "DE"),
            ("example.jp", "133.130.1.1", "JP"), ("example.in", "103.21.1.1", "IN") };
        switch (r.Op)
        {
            case Ops.Live:
                var samples = new List<LiveSample>();
                for (long t = started - 299; t <= now; t++)
                {
                    long seq = t - started + 300;
                    if (seq <= r.Since) continue;
                    var sample = new LiveSample { Seq = seq, Time = t };
                    for (int i = 0; i < apps.Count; i++)
                    {
                        var a = new AppTraffic { Key = apps[i].Key,
                            In = (long)((Math.Sin(t / (9.0 + i)) + 1.3) * (90000 / (i + 1))),
                            Out = (long)((Math.Cos(t / (13.0 + i)) + 1.3) * (25000 / (i + 1))) };
                        sample.Apps.Add(a);
                        sample.In += a.In; sample.Out += a.Out;
                    }
                    samples.Add(sample);
                }
                return new Response { Live = new LiveData { Samples = samples, SessionIn = 850_000_000, SessionOut = 120_000_000, StartedAt = started - 300 } };
            case Ops.Apps: return new Response { Apps = apps };
            case Ops.Series:
                var series = new List<SeriesPoint>();
                var bucket = Math.Max(1, r.BucketSeconds);
                for (long t = r.From / bucket * bucket; t <= r.To && series.Count < 2000; t += bucket)
                    series.Add(new SeriesPoint { Time = t, In = (long)((Math.Sin(t / 30.0) + 1.4) * 100000), Out = (long)((Math.Cos(t / 40.0) + 1.4) * 30000) });
                return new Response { Series = series };
            case Ops.AppUsage:
                return new Response { Usage = apps.Select((a, i) => new UsageRow { Key = a.Key, Name = a.Name, Path = a.Path, In = 120_000_000 / (i + 1), Out = 15_000_000 / (i + 1) }).ToList() };
            case Ops.HostUsage:
                return new Response { Usage = hosts.Select((h, i) => new UsageRow { Key = h.Item2, Name = h.Item1, Country = h.Item3, In = 80_000_000 / (i + 1), Out = 9_000_000 / (i + 1) }).ToList() };
            case Ops.TrafficTypes:
                return new Response { Usage = [new UsageRow { Key = "HTTPS", Name = "HTTPS", In = 150_000_000, Out = 20_000_000 }, new UsageRow { Key = "DNS", Name = "DNS", In = 200_000, Out = 100_000 }] };
            case Ops.Map:
                return new Response { Map = hosts.Select((h, i) => new MapRow { Country = h.Item3, AppKey = apps[i % apps.Count].Key, In = 80_000_000 / (i + 1), Out = 9_000_000 / (i + 1) }).ToList() };
            case Ops.GeoStatus: return new Response { Geo = new GeoInfo { Available = true, UpdatedAt = now } };
            case Ops.AppStarts: return new Response { Starts = [new AppStart { Time = now - 60, AppKey = apps[0].Key }] };
            case Ops.Totals: return new Response { Totals = new TrafficTotals { In = 300_000_000, Out = 40_000_000 } };
            case Ops.DataUsage: return new Response { DataUsage = new DataUsageInfo { Today = 340_000_000, Month = 8_000_000_000, DayResets = now + 3600, MonthResets = now + 864000 } };
            case Ops.Connections:
            case Ops.ConnectionHistory:
                return new Response { Connections = hosts.Select((h, i) => new ConnectionInfo {
                    AppKey = apps[i % apps.Count].Key, AppName = apps[i % apps.Count].Name, AppPath = apps[i % apps.Count].Path,
                    Domain = h.Item1, Ip = h.Item2, Country = h.Item3, RemotePort = 443, LocalPort = 50000 + i,
                    Protocol = "TCP", In = 8_000_000 / (i + 1), Out = 900_000 / (i + 1), First = now - 120, Last = now, Active = i < 4 }).ToList() };
            case Ops.Alerts:
                return new Response { Alerts = new List<AlertInfo> {
                    new() { Id = 1, Time = now - 300, Kind = AlertKinds.NewApp, Title = "Firefox accessed the network", Detail = "First connection to www.google.com", AppKey = apps[0].Key },
                    new() { Id = 2, Time = now - 120, Kind = AlertKinds.NewDevice, Title = "New device joined the network", Detail = "Printer at 192.168.1.20" },
                    new() { Id = 3, Time = now - 30, Kind = AlertKinds.Unusual, Title = "Unusual traffic", Detail = "Chromium uploaded more data than usual", AppKey = apps[1].Key }
                }.Where(a => a.Id > r.Since).ToList() };
            case Ops.Devices:
                return new Response { Devices = [
                    new DeviceInfo { Ip = "192.168.1.1", Mac = "00:11:22:33:44:55", Name = "Router" },
                    new DeviceInfo { Ip = "192.168.1.20", Mac = "00:11:22:33:44:66", Name = "Printer" },
                    new DeviceInfo { Ip = "192.168.1.30", Mac = "02:11:22:33:44:77", Name = "Phone" }] };
            case Ops.GetSettings: return new Response { Settings = settings };
            case Ops.SetSettings:
                if (r.Settings != null) settings = r.Settings;
                return new Response { Settings = settings };
            case Ops.Firewall: return new Response { Firewall = firewall };
            case Ops.SetFirewall:
                if (r.Firewall is { } f)
                {
                    if (f.Enabled is { } enabled) firewall.Enabled = enabled;
                    if (f.BlockAll is { } all) firewall.BlockAll = all;
                    if (f.AskToConnect is { } ask) firewall.AskToConnect = ask;
                    if (f.SwitchProfile != null) firewall.ActiveProfile = f.SwitchProfile;
                }
                return new Response { Firewall = firewall };
            case Ops.SetAppMode:
            case Ops.SetBlocked:
                var changed = apps.FirstOrDefault(a => a.Key == r.AppKey);
                if (changed != null)
                {
                    changed.Mode = r.Op == Ops.SetBlocked ? (r.Flag ? AppModes.Block : AppModes.Allow) : r.Mode;
                    changed.Blocked = changed.Mode == AppModes.Block;
                }
                return new Response();
            case Ops.Protection: return new Response { Protection = new ProtectionStatus { BlockedDomains = 120, ListsUpdatedAt = now } };
            case Ops.Blocked:
                return new Response { Blocked = [new BlockedInfo { Time = now - 10, AppPath = apps[4].Path, Direction = "Out", RemoteIp = "192.0.2.1", RemotePort = 443, LocalPort = 51000, Protocol = "TCP", Count = 2 }] };
            case Ops.NetworkUsage:
                return new Response { Usage = [new UsageRow { Key = "Home Wi-Fi", Name = "Home Wi-Fi", In = 300_000_000, Out = 40_000_000 }] };
            default: return new Response();
        }
    }
}
