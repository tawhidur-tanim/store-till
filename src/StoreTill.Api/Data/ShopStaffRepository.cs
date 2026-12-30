using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

public class ShopStaffRepository(DatabaseSettings settings)
{
    public async Task<IEnumerable<StaffMember>> ListAsync(string store, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<StaffMember>("""
            select number as Number, name as Name, manager as Manager, pin_hash as PinHash
            from dbo.shop_staff
            where store = @store and left_at is null
            order by number
            """, new { store = Sql.Ansi(store) }, cancel);
    }

    public async Task<(int Number, string Pin)> AddAsync(string store, string name, bool manager, string who)
    {
        var pin = Pin.New();
        await using var db = new SqlConnection(settings.ConnectionString);
        // Numbers are never reused.
        var number = await db.QuerySingleAsync<int>("""
            insert into dbo.shop_staff (store, number, name, manager, pin_hash, added_by)
            output inserted.number
            select @store, coalesce(max(number), 100) + 1, @name, @manager, @hash, @who
            from dbo.shop_staff with (updlock, serializable)
            where store = @store
            """, new { store = Sql.Ansi(store), name, manager, hash = Pin.Hash(pin), who });
        return (number, pin);
    }

    public async Task RemoveAsync(string store, int number, string who)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        await db.ExecuteAsync("""
            update dbo.shop_staff
            set left_at = sysutcdatetime(), removed_by = @who
            where store = @store and number = @number and left_at is null
            """, new { store = Sql.Ansi(store), number, who });
    }
}
