using System.Globalization;
using System.IO;
using StoreTill.Client;

namespace StoreTill.Desktop;

/// <summary>What the till was doing, for support to read. The last full file is kept as well.</summary>
public class TillLog(string path) : ITillLog
{
    private const int FullAt = 1_000_000;

    public void Write(string text)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > FullAt)
                File.Move(path, path + ".old", overwrite: true);
            File.AppendAllText(path, $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {text}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth stopping a sale for.
        }
    }
}
