using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Warehouse.Application;

namespace Warehouse.Desktop.Storage;

internal sealed class ArgonPasswords : IPasswordHasher
{
    // One supported PHC profile. Reject untrusted cost fields before allocating memory.
    private const int MemoryKiB = 19456, Iterations = 2, SaltBytes = 16, DigestBytes = 32;
    private const string Prefix = "$argon2id$v=19$m=19456,t=2,p=1$";

    public string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var digest = Derive(password, salt);
        return Prefix + Encode(salt) + "$" + Encode(digest);
    }

    public bool Verify(string password, string hash)
    {
        if (string.IsNullOrEmpty(password) || hash is null || hash.Length != Prefix.Length + 22 + 1 + 43 ||
            !hash.StartsWith(Prefix, StringComparison.Ordinal) || hash[Prefix.Length + 22] != '$') return false;
        try
        {
            var saltPart = hash.Substring(Prefix.Length, 22);
            var digestPart = hash[(Prefix.Length + 23)..];
            var salt = Convert.FromBase64String(saltPart + "==");
            var expected = Convert.FromBase64String(digestPart + "=");
            return salt.Length == SaltBytes && expected.Length == DigestBytes &&
                Encode(salt) == saltPart && Encode(expected) == digestPart &&
                CryptographicOperations.FixedTimeEquals(expected, Derive(password, salt));
        }
        catch (FormatException) { return false; }
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');

    private static byte[] Derive(string password, byte[] salt)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var kdf = new Argon2id(bytes) { Salt = salt, MemorySize = MemoryKiB, Iterations = Iterations, DegreeOfParallelism = 1 };
            return kdf.GetBytes(DigestBytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
