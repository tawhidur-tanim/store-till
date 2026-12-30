using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StoreTill.Core;

namespace StoreTill.Desktop;

public class KeyFile(string path)
{
    public TillKey? Read()
    {
        if (!File.Exists(path))
            return null;
        var saved = JsonSerializer.Deserialize<TillKey>(File.ReadAllText(path))!;
        try
        {
            var key = ProtectedData.Unprotect(Convert.FromBase64String(saved.Key), null, DataProtectionScope.CurrentUser);
            return saved with { Key = Encoding.UTF8.GetString(key) };
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return saved with { Key = "" };
        }
    }

    public void Save(TillKey key)
    {
        // Windows encrypts the key, so a copied file is no use on another PC.
        var secret = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Key), null, DataProtectionScope.CurrentUser));
        // Written beside it first, so a full disk can't leave half a key.
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(key with { Key = secret }));
        File.Move(path + ".new", path, overwrite: true);
    }
}
