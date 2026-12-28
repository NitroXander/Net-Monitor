using System.Text.Json;

namespace Microsoft.Win32;

public enum RegistryValueKind { Unknown = 0, String = 1, ExpandString = 2, Binary = 3, DWord = 4, MultiString = 7, QWord = 11 }
public enum UserPreferenceCategory { General = 1, Color = 2, Desktop = 3, LocalMachine = 4, Policy = 5, Power = 6, Window = 7 }
public class UserPreferenceChangedEventArgs : EventArgs
{
    public UserPreferenceCategory Category { get; }
    public UserPreferenceChangedEventArgs(UserPreferenceCategory category) { Category = category; }
}
public delegate void UserPreferenceChangedEventHandler(object sender, UserPreferenceChangedEventArgs e);

/// <summary>Stores per-user preferences in a JSON file on Linux.</summary>
public sealed class RegistryKey : IDisposable
{
    private readonly string _path;
    private static readonly object Gate = new();
    private static Dictionary<string, Dictionary<string, JsonElement>>? _data;

    internal RegistryKey(string path) { _path = Normalize(path); }

    private static string Normalize(string path) => path.Replace('/', '\\').Trim('\\');

    internal static string FilePath
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("NETMONITOR_CONFIG_DIR");
            var dir = !string.IsNullOrEmpty(custom) ? custom :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetMonitor");
            return Path.Combine(dir, "preferences.json");
        }
    }

    private static Dictionary<string, Dictionary<string, JsonElement>> Data
    {
        get
        {
            if (_data != null) return _data;
            try
            {
                if (File.Exists(FilePath))
                    _data = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(File.ReadAllText(FilePath));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            _data = _data == null ? new(StringComparer.OrdinalIgnoreCase) : new(_data, StringComparer.OrdinalIgnoreCase);
            return _data;
        }
    }

    private static void Save()
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, true);
    }

    private string Combine(string sub) => string.IsNullOrEmpty(sub) ? _path : Normalize(_path + "\\" + sub);

    public RegistryKey CreateSubKey(string subkey) => CreateSubKey(subkey, true);
    public RegistryKey CreateSubKey(string subkey, bool writable)
    {
        lock (Gate)
        {
            var path = Combine(subkey);
            if (!Data.ContainsKey(path))
            {
                Data[path] = new(StringComparer.OrdinalIgnoreCase);
                Save();
            }
            return new RegistryKey(path);
        }
    }

    public RegistryKey? OpenSubKey(string name) => OpenSubKey(name, false);
    public RegistryKey? OpenSubKey(string name, bool writable)
    {
        lock (Gate)
        {
            var path = Combine(name);
            if (path.EndsWith(@"Themes\Personalize", StringComparison.OrdinalIgnoreCase))
            {
                bool light = false;
                if (Avalonia.Application.Current?.PlatformSettings is { } settings)
                    light = settings.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Light;
                var key = new RegistryKey(path);
                Data[path] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["AppsUseLightTheme"] = JsonSerializer.SerializeToElement(light ? 1 : 0),
                    ["SystemUsesLightTheme"] = JsonSerializer.SerializeToElement(light ? 1 : 0)
                };
                return key;
            }
            if (Data.ContainsKey(path) || Data.Keys.Any(k => k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
                return new RegistryKey(path);
            return null;
        }
    }

    public object? GetValue(string? name) => GetValue(name, null);
    public object? GetValue(string? name, object? defaultValue)
    {
        lock (Gate)
        {
            if (!Data.TryGetValue(_path, out var values)) return defaultValue;
            var pair = values.FirstOrDefault(kv => string.Equals(kv.Key, name ?? "", StringComparison.OrdinalIgnoreCase));
            if (pair.Key == null) return defaultValue;
            var v = pair.Value;
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.TryGetInt32(out var i) ? i : v.GetInt64(),
                JsonValueKind.True => 1,
                JsonValueKind.False => 0,
                JsonValueKind.Array => v.EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
                _ => defaultValue
            };
        }
    }

    public void SetValue(string name, object value) => SetValue(name, value, RegistryValueKind.Unknown);
    public void SetValue(string name, object value, RegistryValueKind kind)
    {
        lock (Gate)
        {
            if (!Data.TryGetValue(_path, out var values))
                Data[_path] = values = new(StringComparer.OrdinalIgnoreCase);
            foreach (var k in values.Keys.Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToArray())
                values.Remove(k);
            values[name] = JsonSerializer.SerializeToElement(value, value.GetType());
            Save();
        }
    }

    public void DeleteValue(string name) => DeleteValue(name, true);
    public void DeleteValue(string name, bool throwOnMissingValue)
    {
        lock (Gate)
        {
            if (Data.TryGetValue(_path, out var values))
            {
                foreach (var k in values.Keys.Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToArray())
                    values.Remove(k);
                Save();
            }
        }
    }

    public void DeleteSubKeyTree(string subkey) => DeleteSubKeyTree(subkey, true);
    public void DeleteSubKeyTree(string subkey, bool throwOnMissingSubKey)
    {
        lock (Gate)
        {
            var path = Combine(subkey);
            foreach (var k in Data.Keys.Where(k => k.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                         k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)).ToArray())
                Data.Remove(k);
            Save();
        }
    }

    public string[] GetValueNames()
    {
        lock (Gate) return Data.TryGetValue(_path, out var v) ? v.Keys.ToArray() : [];
    }

    public string[] GetSubKeyNames()
    {
        lock (Gate)
        {
            var prefix = _path + "\\";
            return Data.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(k => k[prefix.Length..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public void Close() { }
    public void Dispose() { }
}

public static class Registry
{
    public static RegistryKey CurrentUser { get; } = new("HKEY_CURRENT_USER");
    public static RegistryKey LocalMachine { get; } = new("HKEY_LOCAL_MACHINE");
}

public static class SystemEvents
{
    public static event UserPreferenceChangedEventHandler? UserPreferenceChanged;
    static SystemEvents()
    {
        try
        {
            var settings = Avalonia.Application.Current?.PlatformSettings;
            if (settings != null)
                settings.ColorValuesChanged += (_, _) =>
                    UserPreferenceChanged?.Invoke(null!, new UserPreferenceChangedEventArgs(UserPreferenceCategory.General));
        }
        catch (Exception) { }
    }
}
