namespace StoreTill.Core;

/// <summary>What a till gets from head office when it is enrolled. It sends the id and key with every request.</summary>
public record TillKey(int Id, string Store, int Till, string Key);

/// <summary>What a till says about itself every few minutes, so support can see which ones need help.</summary>
public record TillStatus(string Version, int Waiting, int Refused, DateTimeOffset? Time = null);
