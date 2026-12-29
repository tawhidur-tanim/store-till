namespace StoreTill.Api.Data;

/// <summary>So that the stores can be given the connection string by dependency injection.</summary>
public record DatabaseSettings(string ConnectionString);
