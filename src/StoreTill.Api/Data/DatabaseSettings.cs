using System.Data;
using Dapper;

namespace StoreTill.Api.Data;

public record DatabaseSettings(string ConnectionString)
{
    // Dapper sends the old datetime type, which can be 2 ms out.
    static DatabaseSettings() => SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);
}
