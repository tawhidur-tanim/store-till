using System.Security.Cryptography;

namespace StoreTill.Core;

/// <summary>Someone who works on the tills of one store.</summary>
public record StaffMember(int Number, string Name, bool Manager, string PinHash);

public static class Pin
{
    private const int SaltSize = 16;
    private const int Rounds = 100_000;

    public static string New() => RandomNumberGenerator.GetString("0123456789", 6);

    public static string Hash(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return Convert.ToBase64String([.. salt, .. Stretch(pin, salt)]);
    }

    public static bool Matches(string pin, string hash)
    {
        var bytes = Convert.FromBase64String(hash);
        return CryptographicOperations.FixedTimeEquals(bytes.AsSpan(SaltSize), Stretch(pin, bytes[..SaltSize]));
    }

    private static byte[] Stretch(string pin, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(pin, salt, Rounds, HashAlgorithmName.SHA256, 32);
}
