using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api;

/// <summary>Which tills there are, and their keys.</summary>
public class Tills(string connectionString)
{
    // No 0, O, 1 or I, because someone in the shop types it in.
    private const string CodeLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public async Task<bool> HasStoreAsync(string store)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.ExecuteScalarAsync<int>("select count(*) from dbo.tills where store = @store", new { store = Ansi(store) }) > 0;
    }

    /// <summary>Makes a code that enrols this till once, within a day.</summary>
    public async Task<string> NewCodeAsync(string store, int till, string who) => (await NewCodeAsync(store, till, who, null))!;

    /// <summary>Null, and no new code, if the till's newest event is no longer the one given.</summary>
    public async Task<string?> NewCodeAsync(string store, int till, string who, long? after)
    {
        var code = RandomNumberGenerator.GetString(CodeLetters, 10);
        await using var db = new SqlConnection(connectionString);
        var made = await db.ExecuteScalarAsync<bool>("""
            set xact_abort on;
            begin transaction;
            insert into dbo.tills (store, till)
            select @store, @till
            where not exists (select 1 from dbo.tills with (updlock, serializable) where store = @store and till = @till);

            -- Locked first, so the same form sent twice at once can't pass the check twice.
            declare @id int = (select id from dbo.tills with (updlock) where store = @store and till = @till);
            declare @made bit = case when @after is null
                or @after = (select coalesce(max(id), 0) from dbo.till_events where till_id = @id) then 1 else 0 end;

            -- A till has one code at a time, so this cancels the one before.
            update dbo.tills
            set code_hash = @hash, code_expires_at = dateadd(day, 1, sysutcdatetime())
            where id = @id and @made = 1;

            insert into dbo.till_events (till_id, what, who)
            select @id, 'Code made', @who
            where @made = 1;
            commit;
            select @made;
            """, new { store = Ansi(store), till, hash = Hash(code), who, after });
        return made ? code : null;
    }

    /// <summary>Swaps a code for a new key. The till's old key stops working. Null means the code is wrong, used or too old.
    /// A till that was set up before says which one it is, so another till's code changes nothing.</summary>
    public async Task<TillKey?> EnrolAsync(string code, string? store = null, int? till = null)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var db = new SqlConnection(connectionString);
        return await db.QuerySingleOrDefaultAsync<TillKey>("""
            set xact_abort on;
            declare @used table (till_id int);
            -- Found first without a lock, so this and blocking lock the same row first and can't deadlock.
            declare @id int = (select id from dbo.tills where code_hash = @code);
            begin transaction;
            update dbo.tills
            set key_hash = @hash, blocked_at = null, code_hash = null, code_expires_at = null
            output inserted.id into @used
            where id = @id and code_hash = @code and code_expires_at > sysutcdatetime()
              and (@store is null or (store = @store and till = @till));

            insert into dbo.till_events (till_id, what, who)
            select till_id, 'Set up', N'The till'
            from @used;
            commit;

            select id as Id, store as Store, till as Till, @key as [Key]
            from dbo.tills
            where id in (select till_id from @used);
            """, new { code = Hash(code.Trim().ToUpperInvariant()), hash = Hash(key), key, store = Ansi(store), till });
    }

    /// <summary>Returns the till's store and number if the key is right and the till isn't blocked.</summary>
    public async Task<(string Store, int Till)?> CheckAsync(int id, string key)
    {
        await using var db = new SqlConnection(connectionString);
        var row = await db.QuerySingleOrDefaultAsync<(string Store, int Till, byte[]? KeyHash)>(
            "select store, till, key_hash from dbo.tills where id = @id and blocked_at is null", new { id });
        return row.KeyHash is not null && CryptographicOperations.FixedTimeEquals(row.KeyHash, Hash(key)) ? (row.Store, row.Till) : null;
    }

    /// <summary>For a lost or stolen till. A code not used yet stops working too.</summary>
    public async Task BlockAsync(string store, int till, string who)
    {
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            set xact_abort on;
            begin transaction;
            -- Blocking again changes nothing, so it can't cancel a code made since. A till that was never set up
            -- has no key to stop, only the code, so that one is still cancelled.
            declare @blocked table (id int);
            update dbo.tills
            set blocked_at = sysutcdatetime(), code_hash = null, code_expires_at = null
            output inserted.id into @blocked
            where store = @store and till = @till and (blocked_at is null or (key_hash is null and code_hash is not null));

            insert into dbo.till_events (till_id, what, who)
            select id, 'Blocked', @who
            from @blocked;
            commit;
            """, new { store = Ansi(store), till, who });
    }

    public async Task SeenAsync(string store, int till, TillStatus status)
    {
        int? ahead = status.Time is { } time ? (int)Math.Clamp((time - DateTimeOffset.UtcNow).TotalSeconds, int.MinValue, int.MaxValue) : null;
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            update dbo.tills
            set last_seen_at = sysutcdatetime(), version = @Version, waiting = @Waiting, refused = @Refused, clock_ahead = @ahead
            where store = @store and till = @till
            """, new { store = Ansi(store), till, status.Version, status.Waiting, status.Refused, ahead });
    }

    public static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static DbString Ansi(string? value) => new() { Value = value, IsAnsi = true, Length = 10 };
}
