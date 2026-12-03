using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StorageSense.Core;

public sealed class SecurityState
{
    public string? PasswordHash { get; set; }
    public string? Salt { get; set; }
    public int Iterations { get; set; } = 120_000;
}

public static class SecurityManager
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int DefaultIterations = 120_000;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static bool HasPassword()
    {
        var state = Load();
        return !string.IsNullOrWhiteSpace(state.PasswordHash) && !string.IsNullOrWhiteSpace(state.Salt);
    }

    public static void SetPassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
            throw new ArgumentException("Password must be at least 6 characters.", nameof(password));

        AppPaths.EnsureCreated();
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            HashBytes);
        var state = new SecurityState
        {
            PasswordHash = Convert.ToBase64String(hash),
            Salt = Convert.ToBase64String(salt),
            Iterations = DefaultIterations
        };
        var tmp = AppPaths.SecurityPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, AppPaths.SecurityPath, overwrite: true);
    }

    public static bool VerifyPassword(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var state = Load();
        if (string.IsNullOrWhiteSpace(state.PasswordHash) || string.IsNullOrWhiteSpace(state.Salt))
            return false;

        try
        {
            var salt = Convert.FromBase64String(state.Salt);
            var expected = Convert.FromBase64String(state.PasswordHash);
            var iterations = state.Iterations > 0 ? state.Iterations : DefaultIterations;
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    private static SecurityState Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SecurityPath)) return new SecurityState();
            var json = File.ReadAllText(AppPaths.SecurityPath);
            return JsonSerializer.Deserialize<SecurityState>(json) ?? new SecurityState();
        }
        catch
        {
            return new SecurityState();
        }
    }
}
