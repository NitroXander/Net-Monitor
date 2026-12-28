using System.Security.AccessControl;
using System.Security.Principal;
using NetMonitor.Core;

namespace NetMonitor.Service;

/// <summary>Installs a verified newer release for the installed Windows service, without running Setup.</summary>
internal static class ServiceUpdater
{
    private static readonly object Gate = new();
    private static bool s_busy;

    public static async Task<Response> ApplyAsync(Request request)
    {
        var install = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        var registered = InstalledService.ExecutablePath();
        if (registered is null || !UpdatePackage.SameDirectory(Path.GetDirectoryName(registered)!, install))
            return Response.Fail("This NetMonitor service is not running as the installed Windows service.");
        if (request.AppKey is null || !UpdatePackage.SameDirectory(request.AppKey, install))
            return Response.Fail("The app and the installed NetMonitor service are in different folders.");

        var tag = request.Text;
        if (UpdatePackage.ParseVersion(tag) is not { } version || version <= UpdatePackage.CurrentVersion)
            return Response.Fail("The update must be newer than the installed version.");

        lock (Gate)
        {
            if (s_busy)
                return Response.Fail("An update is already being installed.");
            s_busy = true;
        }

        string? stage = null;
        try
        {
            EnsureProtected(install);
            Cleanup(install);
            stage = Path.Combine(install, UpdatePackage.StagingPrefix + Guid.NewGuid().ToString("N"));
            CreateStaging(stage);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var cancel = timeout.Token;
            var release = await UpdatePackage.GetReleaseAsync(tag!, cancel);
            var zip = Path.Combine(stage, "update.zip");
            var hash = await UpdatePackage.ExpectedHashAsync(release, cancel);

            var reused = false;
            if (IsLocalFile(request.Path))
            {
                try
                {
                    await using (var input = new FileStream(request.Path!, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                    await using (var output = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                        await UpdatePackage.CopyLimitedAsync(input, output, 0, null, cancel);
                    await UpdatePackage.VerifyAsync(zip, hash, cancel);
                    reused = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
                {
                    Log.Warn("Could not reuse the downloaded update: " + ex.Message);
                    UpdatePackage.TryDeleteFile(zip);
                }
            }
            if (!reused)
                await UpdatePackage.DownloadAsync(release, zip, null, cancel);

            UpdatePackage.Extract(zip, Path.Combine(stage, "new"), release.Version);
            UpdatePackage.TryDeleteFile(zip);

            var process = UpdateRunner.Start(stage, install, release.Version, service: true);
            Log.Info($"Installing NetMonitor {release.Version}");
            _ = Task.Run(async () =>
            {
                try { await process.WaitForExitAsync(); }
                catch (Exception ex) { Log.Error("Update process monitoring failed", ex); }
                finally
                {
                    process.Dispose();
                    lock (Gate) s_busy = false;
                }
            });
            return new Response { UpdateStatusPath = Path.Combine(stage, "status.txt") };
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            if (stage is not null)
                UpdatePackage.TryDeleteDirectory(stage);
            lock (Gate) s_busy = false;
            return Response.Fail(ex is OperationCanceledException ? "Preparing the update timed out." : ex.Message);
        }
    }

    private static bool IsLocalFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return false;
        if (path.IndexOf(':', 2) >= 0)
            return false;
        try
        {
            var drive = new DriveInfo(path[..1]);
            return drive.DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void CreateStaging(string stage)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(admins);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(stage).Create(security);
    }

    /// <summary>The service only replaces files in a folder that ordinary users cannot modify.</summary>
    private static void EnsureProtected(string install)
    {
        var directory = new DirectoryInfo(install);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The installation folder is a link, so NetMonitor cannot update it automatically.");

        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null).Value,
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", // TrustedInstaller
        };
        const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var acl = directory.GetAccessControl();
        if (acl.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !trusted.Contains(owner.Value))
            throw new InvalidOperationException("The installation folder is owned by a non-administrator account. Install NetMonitor in Program Files to use in-app updates.");
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow)
                continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            // Generic write and generic all rights.
            var generic = (int)rule.FileSystemRights & (0x40000000 | 0x10000000);
            if (!trusted.Contains(sid.Value) && ((rule.FileSystemRights & writes) != 0 || generic != 0))
                throw new InvalidOperationException("Other users can modify the installation folder. Install NetMonitor in Program Files to use in-app updates.");
        }
    }

    public static void Cleanup(string? install = null)
    {
        try
        {
            install ??= AppContext.BaseDirectory;
            foreach (var dir in Directory.EnumerateDirectories(install, UpdatePackage.StagingPrefix + "*"))
            {
                if (File.Exists(Path.Combine(dir, "keep")))
                    continue;
                var status = Path.Combine(dir, "status.txt");
                if (File.Exists(status))
                {
                    var (state, _) = UpdateRunner.ReadStatus(status);
                    // Keep recent results so the app can read them.
                    if (state == "working" && DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) < TimeSpan.FromHours(1))
                        continue;
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(status) < TimeSpan.FromMinutes(10))
                        continue;
                }
                else if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) < TimeSpan.FromHours(1))
                    continue;
                UpdatePackage.TryDeleteDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not clean up previous updates: " + ex.Message);
        }
    }
}
