using System.Diagnostics;

namespace NetMonitor.Core;

public static class InstalledService
{
    public static string? ExecutablePath()
    {
        const string exe = "/opt/netmonitor/netmonitor-service";
        return File.Exists(exe) &&
               (File.Exists("/etc/systemd/system/netmonitor.service") ||
                File.Exists("/lib/systemd/system/netmonitor.service") ||
                File.Exists("/usr/lib/systemd/system/netmonitor.service"))
            ? exe : null;
    }
}

public static class UpdateRunner
{
    public const string Script = """
        #!/bin/sh
        stage=$1
        install=$2
        kind=$3
        status="$stage/status.txt"
        backup="$stage/backup"
        umask 022
        sleep 1

        fail() {
            printf 'failed\n%s\n' "$1" > "$status"
            exit 1
        }

        if [ "$kind" = service ]; then
            systemctl stop netmonitor.service || fail "Could not stop the NetMonitor service."
        fi

        mkdir -p "$backup" || fail "Could not create a backup."
        for item in "$install"/* "$install"/.[!.]*; do
            [ -e "$item" ] || [ -L "$item" ] || continue
            name=${item##*/}
            case "$name" in .netmonitor-update-*) continue ;; esac
            if ! mv "$item" "$backup/"; then
                for saved in "$backup"/* "$backup"/.[!.]*; do
                    [ -e "$saved" ] || [ -L "$saved" ] || continue
                    mv "$saved" "$install/"
                done
                [ "$kind" = service ] && systemctl start netmonitor.service
                fail "Could not back up the installed version."
            fi
        done

        ok=1
        if [ -f "$stage/update.deb" ]; then
            # Restore the old files first so dpkg can replace a consistent installation.
            for saved in "$backup"/* "$backup"/.[!.]*; do
                [ -e "$saved" ] || [ -L "$saved" ] || continue
                cp -a "$saved" "$install/" || ok=0
            done
            if [ "$ok" = 1 ]; then
                DEBIAN_FRONTEND=noninteractive dpkg -i "$stage/update.deb" || ok=0
            fi
        else
            for item in "$stage"/new/* "$stage"/new/.[!.]*; do
                [ -e "$item" ] || [ -L "$item" ] || continue
                mv "$item" "$install/" || ok=0
            done
            if [ "$kind" = service ]; then
                chown -R root:root "$install" || ok=0
                if [ -f "$install/netmonitor.service" ]; then
                    install -m 0644 "$install/netmonitor.service" /etc/systemd/system/netmonitor.service || ok=0
                fi
                systemctl daemon-reload || ok=0
            fi
        fi

        if [ "$ok" = 1 ] && [ "$kind" = service ]; then
            systemctl start netmonitor.service || ok=0
            sleep 2
            systemctl is-active --quiet netmonitor.service || ok=0
        fi

        if [ "$ok" = 1 ]; then
            rm -rf "$backup"
            printf 'success\n' > "$status"
            exit 0
        fi

        [ "$kind" = service ] && systemctl stop netmonitor.service
        for item in "$install"/* "$install"/.[!.]*; do
            [ -e "$item" ] || [ -L "$item" ] || continue
            name=${item##*/}
            case "$name" in .netmonitor-update-*) continue ;; esac
            rm -rf "$item"
        done
        for saved in "$backup"/* "$backup"/.[!.]*; do
            [ -e "$saved" ] || [ -L "$saved" ] || continue
            mv "$saved" "$install/"
        done
        [ "$kind" = service ] && systemctl start netmonitor.service
        fail "The update could not be installed. The previous version was restored."
        """;

    public static Process Start(string stage, string install, string version, bool service)
    {
        var script = Path.Combine(stage, "apply.sh");
        File.WriteAllText(script, Script.Replace("\r\n", "\n"));
        File.WriteAllText(Path.Combine(stage, "status.txt"), "working\n");
        ProcessStartInfo info;
        if (service)
        {
            var runner = new[] { "/usr/bin/systemd-run", "/bin/systemd-run" }.FirstOrDefault(File.Exists)
                ?? throw new IOException("systemd-run is required to update the Linux service.");
            info = new ProcessStartInfo(runner) { UseShellExecute = false };
            info.ArgumentList.Add("--unit=netmonitor-update-" + Guid.NewGuid().ToString("N"));
            info.ArgumentList.Add("--collect");
            info.ArgumentList.Add("/bin/sh");
        }
        else
            info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        info.ArgumentList.Add(script);
        info.ArgumentList.Add(stage);
        info.ArgumentList.Add(install);
        info.ArgumentList.Add(service ? "service" : "portable");
        info.WorkingDirectory = "/";
        return Process.Start(info) ?? throw new IOException("Could not start the update.");
    }

    public static (string State, string Message) ReadStatus(string statusPath)
    {
        try
        {
            using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            var split = text.IndexOf('\n');
            return split < 0 ? (text.Trim(), "") : (text[..split].Trim(), text[(split + 1)..].Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("working", "");
        }
    }
}
