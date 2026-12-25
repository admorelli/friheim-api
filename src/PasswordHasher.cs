using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Friheim.Api;

/// <summary>
/// Argon2id password hashing in PHC string format
/// ($argon2id$v=19$m=19456,t=2,p=1$salt$hash), the same encoding
/// libargon2 verifies in the patched rAthena login-server, so one
/// account works for the game and the panel. Parameters follow the
/// OWASP Password Storage Cheat Sheet minimum for Argon2id
/// (19 MiB memory, 2 iterations, parallelism 1). Every password gets
/// a fresh 16-byte random salt; verification is constant-time.
/// Plain-text passwords are never stored or logged.
/// </summary>
public static class PasswordHasher
{
    public const int MemoryKiB = 19456; // 19 MiB
    public const int Iterations = 2;
    public const int Parallelism = 1;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, MemoryKiB, Iterations, Parallelism);
        return $"$argon2id$v=19$m={MemoryKiB},t={Iterations},p={Parallelism}" +
               $"${B64(salt)}${B64(hash)}";
    }

    public static bool Verify(string password, string encoded)
    {
        if (!TryParse(encoded, out var m, out var t, out var p, out var salt, out var expected))
            return false;
        // Refuse absurd parameters from a tampered row (DoS guard).
        if (m is < 8 * 1024 or > 256 * 1024 || t is < 1 or > 10 || p is < 1 or > 8)
            return false;
        var actual = Derive(password, salt, m, t, p, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool IsArgon2id(string? encoded) =>
        encoded is not null && encoded.StartsWith("$argon2id$", StringComparison.Ordinal);

    private static byte[] Derive(string password, byte[] salt, int memoryKiB,
        int iterations, int parallelism, int length = HashBytes)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKiB,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };
        return argon.GetBytes(length);
    }

    private static string B64(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=');

    private static bool TryParse(string encoded, out int m, out int t, out int p,
        out byte[] salt, out byte[] hash)
    {
        m = t = p = 0;
        salt = hash = Array.Empty<byte>();
        var parts = encoded.Split('$');
        // ["", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash]
        if (parts.Length != 6 || parts[1] != "argon2id" || parts[2] != "v=19")
            return false;
        foreach (var kv in parts[3].Split(','))
        {
            var pair = kv.Split('=');
            if (pair.Length != 2 || !int.TryParse(pair[1], out var value)) return false;
            switch (pair[0])
            {
                case "m": m = value; break;
                case "t": t = value; break;
                case "p": p = value; break;
                default: return false;
            }
        }
        try
        {
            salt = UnB64(parts[4]);
            hash = UnB64(parts[5]);
        }
        catch (FormatException) { return false; }
        return salt.Length >= 8 && hash.Length >= 16;
    }

    private static byte[] UnB64(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }
}
