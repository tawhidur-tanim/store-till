namespace StoreTill.Client;

/// <summary>Where the till writes what support may need to read.</summary>
public interface ITillLog
{
    void Write(string text);
}
