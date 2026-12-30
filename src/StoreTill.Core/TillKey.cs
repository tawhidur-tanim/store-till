namespace StoreTill.Core;

public record TillKey(int Id, string Store, int Till, string Key);

public record TillStatus(string Version, int Waiting, int Refused, DateTimeOffset? Time = null);
