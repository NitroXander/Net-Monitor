using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetMonitor.Core;

namespace NetMonitor.App.Infrastructure;

public sealed record PendingUpdate(string Version, string Tag, string? Notes, string Sha256);

/// <summary>Keeps a downloaded update until NetMonitor starts again, then applies it.</summary>
public static class UpdateInstaller
{
    private static readonly string InstallDirectory = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetMonitor", "updates",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InstallDirectory.ToUpperInvariant())))[..16]);
    private static string ManifestPath => Path.Combine(Root, "pending.json");
    private static string ZipPath(string version) => Path.Combine(Root, $"NetMonitor-{version}.zip");

    private static CancellationTokenSource? s_download;
    private static Task? s_downloadTask;
    private static PendingUpdate? s_pending;
    private static bool s_loaded;

    public static bool IsDownloading => s_downloadTask is { IsCompleted: false };
    public static double Progress { get; private set; }
    public static string? DownloadingVersion { get; private set; }
    public static string? Error { get; private set; }

    public static PendingUpdate? Pending
    {
        get
        {
            if (!s_loaded)
            {
                s_loaded = true;
                try
                {
                    if (File.Exists(ManifestPath))
                    {
                        var pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(ManifestPath));
                        if (pending is not null && UpdatePackage.ParseVersion(pending.Version) is { } version &&
                            version > UpdateChecker.CurrentVersion && File.Exists(ZipPath(pending.Version)))
                            s_pending = pending;
                        else
                            ClearFiles();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Debug.WriteLine(ex);
                }
            }
            return s_pending;
        }
    }

    public static string? UnsupportedReason()
    {
        if (!File.Exists(Path.Combine(InstallDirectory, "NetMonitor.Service.exe")))
            return "This is a development build. In-app updates work with the installed or portable release.";
        return null;
    }

    public static Task DownloadAsync(UpdateResult update)
    {
        if (s_downloadTask is { IsCompleted: false } running)
            return running;
        s_downloadTask = DownloadCoreAsync(update);
        return s_downloadTask;
    }

    private static async Task DownloadCoreAsync(UpdateResult update)
    {
        Error = null;
        if (UnsupportedReason() is { } reason)
        {
            Error = reason;
            UpdateChecker.NotifyChanged();
            return;
        }
        using var cancel = new CancellationTokenSource();
        s_download = cancel;
        DownloadingVersion = update.Version;
        Progress = 0;
        try
        {
            // Let the caller store the task before raising change notifications.
            await Task.Yield();
            UpdateChecker.NotifyChanged();
            var release = update.Release;
            if (release is null)
            {
                var url = update.Url ?? "";
                var tag = Uri.UnescapeDataString(url[(url.LastIndexOf('/') + 1)..]);
                release = await UpdatePackage.GetReleaseAsync(tag, cancel.Token);
            }
            if (UpdatePackage.ParseVersion(release.Version) is not { } version || version <= UpdateChecker.CurrentVersion)
                throw new InvalidDataException("The update is not newer than the current version.");

            Directory.CreateDirectory(Root);
            var hash = await UpdatePackage.ExpectedHashAsync(release, cancel.Token);
            var path = ZipPath(release.Version);
            var progress = new Progress<double>(value =>
            {
                Progress = value;
                UpdateChecker.NotifyChanged();
            });
            await UpdatePackage.DownloadAsync(release, path, progress, cancel.Token);

            // Check the package contents now, so a bad package is reported while the user is here.
            var check = Path.Combine(Root, "check");
            try
            {
                await Task.Run(() =>
                {
                    UpdatePackage.TryDeleteDirectory(check);
                    UpdatePackage.Extract(path, check, release.Version);
                }, cancel.Token);
            }
            catch
            {
                UpdatePackage.TryDeleteFile(path);
                throw;
            }
            finally
            {
                UpdatePackage.TryDeleteDirectory(check);
            }

            var pending = new PendingUpdate(release.Version, release.Tag, update.Notes, hash);
            var temp = ManifestPath + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(pending), cancel.Token);
            File.Move(temp, ManifestPath, overwrite: true);
            var previous = s_pending;
            s_pending = pending;
            s_loaded = true;
            if (previous is not null && previous.Version != pending.Version)
                UpdatePackage.TryDeleteFile(ZipPath(previous.Version));
            if (UpdateChecker.IsSkipped(pending.Version))
                UpdateChecker.SetSkipped(null);
            Progress = 100;
            if (!Application.Current.Windows.OfType<UpdateDialog>().Any())
            {
                var ready = UpdateDialog.PendingResult();
                if (ready is not null)
                    App.Toasts.ShowDetailed($"NetMonitor {pending.Version} is ready", "The update will be installed the next time NetMonitor starts.",
                        () => UpdateDialog.ShowUpdate(null, ready),
                        new ToastAction("Restart now", () => ((App)Application.Current).RestartForUpdate(), Primary: true));
            }
        }
        catch (OperationCanceledException)
        {
            Error = cancel.IsCancellationRequested ? null : "The download timed out. Try again.";
        }
        catch (Exception ex)
        {
            Error = "Could not download the update: " + ex.Message;
        }
        finally
        {
            s_download = null;
            DownloadingVersion = null;
            s_downloadTask = null;
            UpdateChecker.NotifyChanged();
        }
    }

    public static void CancelDownload() => s_download?.Cancel();

    public static void Skip(UpdateResult update)
    {
        if (update.Version is null)
            return;
        if (IsDownloading && DownloadingVersion == update.Version)
            CancelDownload();
        Error = UpdateChecker.SetSkipped(update.Version);
        if (Pending?.Version == update.Version)
            Discard();
        UpdateChecker.NotifyChanged();
    }

    public static void Discard()
    {
        s_pending = null;
        s_loaded = true;
        ClearFiles();
        UpdateChecker.NotifyChanged();
    }

    private static void ClearFiles()
    {
        UpdatePackage.TryDeleteFile(ManifestPath);
        try
        {
            if (Directory.Exists(Root))
                foreach (var file in Directory.EnumerateFiles(Root))
                    UpdatePackage.TryDeleteFile(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void CleanupPortable()
    {
        try
        {
            if (UsesInstalledService())
                return;
            foreach (var dir in Directory.EnumerateDirectories(InstallDirectory, UpdatePackage.StagingPrefix + "*"))
                if (!File.Exists(Path.Combine(dir, "keep")))
                    UpdatePackage.TryDeleteDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool UsesInstalledService()
    {
        var service = InstalledService.ExecutablePath();
        return service is not null && Path.GetDirectoryName(service) is { } dir &&
               UpdatePackage.SameDirectory(dir, InstallDirectory);
    }

    /// <summary>Applies the downloaded update and starts the new version. Returns false if the current version should continue.</summary>
    public static async Task<bool> ApplyAsync(bool minimized, bool startup)
    {
        if (Pending is not { } pending)
            return false;

        var text = new TextBlock
        {
            Text = $"Updating NetMonitor to version {pending.Version}…",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 15,
            Margin = new Thickness(0, 0, 0, 16),
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(text);
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 6 });
        var window = new Window
        {
            Title = "Updating NetMonitor",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI"),
            Content = panel,
        };
        window.SetResourceReference(Control.BackgroundProperty, "ToastBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        var allowClose = false;
        window.Closing += (_, e) => e.Cancel = !allowClose;
        window.Show();

        string? error = null;
        var retryLater = false;
        try
        {
            var zip = ZipPath(pending.Version);
            await UpdatePackage.VerifyAsync(zip, pending.Sha256);
            string statusPath;
            Process? helper = null;

            if (UsesInstalledService())
            {
                using var client = new ServiceClient();
                Response response = Response.Fail(ServiceClient.NotRunningMessage);
                // At sign-in the service may still be starting.
                for (var attempt = 0; attempt < (startup ? 10 : 1); attempt++)
                {
                    response = await client.SendAsync(new Request
                    {
                        Op = Ops.ApplyUpdate,
                        Text = pending.Tag,
                        Path = zip,
                        AppKey = InstallDirectory,
                    });
                    if (response.Ok || response.Error != ServiceClient.NotRunningMessage)
                        break;
                    if (startup)
                        await Task.Delay(1000);
                }
                if (!response.Ok)
                {
                    retryLater = response.Error == ServiceClient.NotRunningMessage;
                    throw new InvalidOperationException(response.Error ?? "The NetMonitor service could not install the update.");
                }
                statusPath = response.UpdateStatusPath ?? throw new InvalidOperationException("The service did not report the update status.");
                var stage = Path.GetDirectoryName(Path.GetFullPath(statusPath));
                if (stage is null || !Path.GetFileName(stage).StartsWith(UpdatePackage.StagingPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !UpdatePackage.SameDirectory(Path.GetDirectoryName(stage)!, InstallDirectory))
                    throw new InvalidOperationException("The service reported an invalid update location.");
            }
            else
            {
                var stage = Path.Combine(InstallDirectory, UpdatePackage.StagingPrefix + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(stage);
                    await Task.Run(() => UpdatePackage.Extract(zip, Path.Combine(stage, "new"), pending.Version));
                    helper = UpdateRunner.Start(stage, InstallDirectory, pending.Version, service: false);
                    statusPath = Path.Combine(stage, "status.txt");
                }
                catch
                {
                    UpdatePackage.TryDeleteDirectory(stage);
                    throw;
                }
            }

            try
            {
                var deadline = DateTime.UtcNow.AddMinutes(4);
                while (true)
                {
                    var (state, message) = UpdateRunner.ReadStatus(statusPath);
                    if (state == "success")
                        break;
                    if (state == "failed")
                        throw new InvalidOperationException(message);
                    if (helper is { HasExited: true })
                    {
                        (state, message) = UpdateRunner.ReadStatus(statusPath);
                        if (state == "success")
                            break;
                        throw new InvalidOperationException(message.Length > 0 ? message : "The update stopped unexpectedly.");
                    }
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException("The update did not finish in time.");
                    await Task.Delay(300);
                }
            }
            finally
            {
                helper?.Dispose();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (error is null)
        {
            Discard();
            try
            {
                var info = new ProcessStartInfo(Path.Combine(InstallDirectory, "NetMonitor.exe"))
                {
                    UseShellExecute = false,
                    WorkingDirectory = InstallDirectory,
                };
                info.ArgumentList.Add("--wait-pid");
                info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--updated");
                if (minimized)
                    info.ArgumentList.Add("--minimized");
                ((App)Application.Current).ReleaseSingleInstance();
                Process.Start(info)?.Dispose();
                ((App)Application.Current).ExitApplication();
                return true;
            }
            catch (Exception ex)
            {
                allowClose = true;
                window.Close();
                MessageBox.Show("NetMonitor was updated, but could not restart automatically. Open NetMonitor again.\n\n" + ex.Message,
                    "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
                ((App)Application.Current).ExitApplication();
                return true;
            }
        }

        allowClose = true;
        window.Close();
        if (!retryLater)
            Discard();
        Error = "Could not install the update: " + error;
        MessageBox.Show(Error + $"\n\nNetMonitor {UpdateChecker.CurrentVersionText} will continue to run.",
            "NetMonitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }
}
