using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StoreTill.Core;

namespace StoreTill.Desktop;

/// <summary>
/// Keeps the till's key on disk. Windows encrypts the key, so a copy of the file is no use on another computer.
/// The store and till number stay readable, so a till with a damaged key still knows which one it is.
/// </summary>
public class KeyFile(string path)
{
    /// <summary>Null if the till was never set up. The key is empty if it can't be decrypted.</summary>
    public TillKey? Read()
    {
        if (!File.Exists(path))
            return null;
        var saved = JsonSerializer.Deserialize<TillKey>(File.ReadAllText(path))!;
        try
        {
            return saved with { Key = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(saved.Key), null, DataProtectionScope.CurrentUser)) };
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return saved with { Key = "" };
        }
    }

    public void Save(TillKey key)
    {
        var secret = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Key), null, DataProtectionScope.CurrentUser));
        // Written beside the old file first, so a full disk can't leave half a key.
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(key with { Key = secret }));
        File.Move(path + ".new", path, overwrite: true);
    }
}
