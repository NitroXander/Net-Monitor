using NetMonitor.Core;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Firewall;

/// <summary>
/// The firewall switch, Block All and rule profiles. The apps table always holds the active profile's modes;
/// switching profile saves them under the old profile and applies the new profile's saved modes.
/// </summary>
internal sealed class FirewallPolicy
{
    private static readonly string[] DefaultProfiles = ["Home", "Public Wi-Fi", "Work"];
    private const int MaxProfiles = 20;

    private readonly UsageStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<string> _profiles;
    private volatile bool _busy;

    public bool Enabled { get; private set; }
    public bool BlockAll { get; private set; }
    public string ActiveProfile { get; private set; }

    public FirewallPolicy(UsageStore store)
    {
        _store = store;
        Enabled = store.GetState("firewall.enabled") != "0";
        BlockAll = store.GetState("firewall.blockAll") == "1";
        _profiles = store.GetState("firewall.profiles") is { Length: > 0 } saved
            ? [.. saved.Split('\n', StringSplitOptions.RemoveEmptyEntries)]
            : [.. DefaultProfiles];
        ActiveProfile = store.GetState("firewall.profile") is { } active && _profiles.Contains(active) ? active : _profiles[0];
        store.SetState("firewall.init." + ActiveProfile, "1");
    }

    /// <summary>The network the PC is on now, from <see cref="Monitoring.NetworkWatcher"/>.</summary>
    public Monitoring.NetworkIdentity? Network { get; private set; }

    public FirewallState State(bool askToConnect) => new()
    {
        Enabled = Enabled,
        BlockAll = BlockAll,
        AskToConnect = askToConnect,
        Profiles = [.. _profiles],
        ActiveProfile = ActiveProfile,
        Busy = _busy,
        Network = Network?.Name,
        AutoProfile = Network is { } network ? AutoProfileFor(network.Id) : null,
    };

    private string? AutoProfileFor(string networkId) =>
        _store.GetState("firewall.auto." + networkId) is { Length: > 0 } profile && _profiles.Contains(profile) ? profile : null;

    /// <summary>Switches to the profile chosen for a network when the PC joins it.</summary>
    public async Task OnNetworkChangedAsync(Monitoring.NetworkIdentity network)
    {
        Network = network;
        if (AutoProfileFor(network.Id) is { } profile && profile != ActiveProfile)
        {
            Log.Info($"Joined {network.Name}: switching to profile {profile}");
            await ApplyAsync(new FirewallChange { SwitchProfile = profile }, CancellationToken.None);
        }
    }

    /// <summary>Makes Windows Firewall match the saved state after a restart.</summary>
    public void Reconcile()
    {
        var wanted = Enabled && BlockAll;
        if (FirewallManager.HasBlockAll() != wanted)
            FirewallManager.SetBlockAll(wanted);
    }

    public async Task<string?> ApplyAsync(FirewallChange change, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        _busy = true;
        try
        {
            return await Task.Run(() => Apply(change), cancel);
        }
        catch (Exception ex)
        {
            Log.Error("Firewall change failed", ex);
            return ex.Message;
        }
        finally
        {
            _busy = false;
            _gate.Release();
        }
    }

    private string? Apply(FirewallChange change)
    {
        if (change.CreateProfile is { } created)
        {
            var name = created.Trim();
            if (name.Length is 0 or > 40 || name.Contains('\n'))
                return "Enter a profile name of up to 40 characters.";
            if (_profiles.Contains(name, StringComparer.OrdinalIgnoreCase))
                return $"A profile called \"{name}\" already exists.";
            if (_profiles.Count >= MaxProfiles)
                return $"You can have up to {MaxProfiles} profiles.";
            _store.SaveProfileModes(name, _store.Apps().Select(a => (a.Key, a.Mode)));
            _store.SetState("firewall.init." + name, "1");
            _profiles.Add(name);
            SaveProfiles();
            Switch(name);
        }
        if (change.DeleteProfile is { } deleted && _profiles.Count > 1 && _profiles.Contains(deleted))
        {
            if (deleted == ActiveProfile)
                Switch(_profiles.First(p => p != deleted));
            _profiles.Remove(deleted);
            _store.DeleteProfile(deleted);
            _store.SetState("firewall.init." + deleted, "");
            SaveProfiles();
        }
        if (change.SwitchProfile is { } target && target != ActiveProfile && _profiles.Contains(target))
            Switch(target);
        if (change.AutoProfile is { } auto)
        {
            if (Network is not { } network)
                return "NetMonitor doesn't know which network this PC is on yet.";
            if (auto.Length > 0 && !_profiles.Contains(auto))
                return $"There is no profile called \"{auto}\".";
            _store.SetState("firewall.auto." + network.Id, auto);
            if (auto.Length > 0 && auto != ActiveProfile)
                Switch(auto);
        }

        if (change.Enabled is { } enabled && enabled != Enabled)
        {
            Enabled = enabled;
            _store.SetState("firewall.enabled", enabled ? "1" : "0");
            foreach (var app in _store.Apps())
            {
                if (app.Mode != AppModes.Allow && app.Path is { } path)
                    TrySetRules(path, enabled ? app.Mode : AppModes.Allow);
            }
            FirewallManager.SetBlockAll(Enabled && BlockAll);
        }
        if (change.BlockAll is { } blockAll && blockAll != BlockAll)
        {
            BlockAll = blockAll;
            _store.SetState("firewall.blockAll", blockAll ? "1" : "0");
            FirewallManager.SetBlockAll(Enabled && BlockAll);
        }
        return null;
    }

    /// <summary>Saves the current modes under the active profile and applies <paramref name="profile"/>'s modes.</summary>
    private void Switch(string profile)
    {
        // Temporary rules belong to the profile being left; its permanent modes are what gets saved.
        var apps = _store.Apps();
        var reverts = _store.ExpiredTemps(long.MaxValue, restart: true).ToDictionary(t => t.Key, t => t.RevertMode);
        var permanent = apps.ToDictionary(a => a.Key, a => reverts.TryGetValue(a.Key, out var revert) ? revert : a.Mode);
        _store.ClearTemps();
        _store.SaveProfileModes(ActiveProfile, permanent.Select(p => (p.Key, p.Value)));
        // A profile that was never used starts as a copy of the current rules.
        var modes = string.IsNullOrEmpty(_store.GetState("firewall.init." + profile))
            ? permanent
            : _store.ProfileModes(profile);
        foreach (var app in apps)
        {
            var mode = modes.GetValueOrDefault(app.Key);
            if (mode == app.Mode)
                continue;
            if (Enabled && app.Path is { } path)
                TrySetRules(path, mode);
            _store.SetMode(app.Key, mode);
        }
        ActiveProfile = profile;
        _store.SetState("firewall.init." + profile, "1");
        _store.SetState("firewall.profile", profile);
        Log.Info($"Firewall profile switched to {profile}");
    }

    private static void TrySetRules(string path, int mode)
    {
        try
        {
            FirewallManager.SetMode(path, mode);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not apply firewall mode {mode} to {path}", ex);
        }
    }

    private void SaveProfiles() => _store.SetState("firewall.profiles", string.Join('\n', _profiles));
}
