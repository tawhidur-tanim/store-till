using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api;

/// <summary>Who can use the tills in each store.</summary>
public class ShopStaff(string connectionString)
{
    public async Task<IEnumerable<StaffMember>> ListAsync(string store)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<StaffMember>("""
            select number as Number, name as Name, manager as Manager, pin_hash as PinHash
            from dbo.shop_staff
            where store = @store and left_at is null
            order by number
            """, new { store = Ansi(store) });
    }

    /// <summary>The highest number given out so far, leavers included.</summary>
    public async Task<int> LastNumberAsync(string store)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QuerySingleAsync<int>("select coalesce(max(number), 100) from dbo.shop_staff where store = @store", new { store = Ansi(store) });
    }

    /// <summary>
    /// Returns their number and PIN. The PIN can't be read again later.
    /// Null means someone else was added after that number, or the same form was sent twice.
    /// </summary>
    public async Task<(int Number, string Pin)?> AddAsync(string store, string name, bool manager, string who, int after)
    {
        var pin = Pin.New();
        await using var db = new SqlConnection(connectionString);
        // Numbers are never used again, so old sales keep pointing at the right person.
        var number = await db.QuerySingleOrDefaultAsync<int?>("""
            insert into dbo.shop_staff (store, number, name, manager, pin_hash, added_by)
            output inserted.number
            select @store, coalesce(max(number), 100) + 1, @name, @manager, @hash, @who
            from dbo.shop_staff with (updlock, serializable)
            where store = @store
            having coalesce(max(number), 100) = @after
            """, new { store = Ansi(store), name, manager, hash = Pin.Hash(pin), who, after });
        return number is { } added ? (added, pin) : null;
    }

    public async Task RemoveAsync(string store, int number, string who)
    {
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            update dbo.shop_staff
            set left_at = sysutcdatetime(), removed_by = @who
            where store = @store and number = @number and left_at is null
            """, new { store = Ansi(store), number, who });
    }

    private static DbString Ansi(string value) => new() { Value = value, IsAnsi = true, Length = 10 };
}
