namespace StoreTill.Client;

/// <summary>Two tills open on the same files could both refund the same item.</summary>
public static class OneTill
{
    /// <summary>Keep what this returns open for as long as the till is. Null means a till is already open on this folder.</summary>
    public static FileStream? Claim(string folder)
    {
        try
        {
            // Nobody else can open the file until this one is closed, and Windows closes it if the till crashes.
            return new FileStream(Path.Combine(folder, "till.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
