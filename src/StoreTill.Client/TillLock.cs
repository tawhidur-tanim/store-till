namespace StoreTill.Client;

public static class TillLock
{
    public static FileStream? Claim(string folder)
    {
        try
        {
            // Windows lets go of the file if the till crashes.
            return new FileStream(Path.Combine(folder, "till.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
