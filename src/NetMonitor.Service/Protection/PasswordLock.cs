using System.Security.Cryptography;
using System.Text;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Protection;

/// <summary>
/// Optional password that guards changes to settings and firewall rules. Only a salted PBKDF2 hash is stored;
/// the service enforces it, since any signed-in user can reach the pipe.
/// </summary>
internal sealed class PasswordLock(UsageStore store)
{
    private const string StateKey = "lock.password";
    private const int Iterations = 210_000;
    private readonly SemaphoreSlim _attempts = new(1, 1);

    public bool IsSet => !string.IsNullOrEmpty(store.GetState(StateKey));

    /// <summary>True when no password is set or <paramref name="password"/> matches. Failed attempts are slowed down.</summary>
    public async Task<bool> CheckAsync(string? password, CancellationToken cancel)
    {
        if (store.GetState(StateKey) is not { Length: > 0 } saved)
            return true;
        if (Verify(saved, password))
            return true;
        // One wrong guess at a time, each costing a second.
        await _attempts.WaitAsync(cancel);
        try
        {
            await Task.Delay(1000, cancel);
        }
        finally
        {
            _attempts.Release();
        }
        Log.Info("Settings password rejected");
        return false;
    }

    /// <summary>Sets a new password, or removes it when empty.</summary>
    public void Set(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            store.SetState(StateKey, "");
            Log.Info("Settings password removed");
            return;
        }
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Hash(password, salt, Iterations);
        store.SetState(StateKey, $"v1:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}");
        Log.Info("Settings password set");
    }

    private static bool Verify(string saved, string? password)
    {
        if (string.IsNullOrEmpty(password))
            return false;
        var parts = saved.Split(':');
        if (parts.Length != 4 || parts[0] != "v1" || !int.TryParse(parts[1], out var iterations))
            return false;
        try
        {
            var expected = Convert.FromBase64String(parts[3]);
            return CryptographicOperations.FixedTimeEquals(Hash(password, Convert.FromBase64String(parts[2]), iterations), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
}
