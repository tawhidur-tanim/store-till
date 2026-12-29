using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;
using StoreTill.Api.Data;

namespace StoreTill.Tests;

public class TillKeyTests(SqlServer sql)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<HttpStatusCode> TryAsync(TillKey key)
    {
        using var api = sql.Client();
        SqlServer.Use(api, key);
        return (await api.GetAsync("products", Cancel)).StatusCode;
    }

    [Fact]
    public async Task Every_address_needs_a_key_except_health_and_enrolling()
    {
        using var api = sql.Client();
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("health", Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync("tills/enrol", new { code = "WRONG" }, Cancel)).StatusCode);
        foreach (var address in new[] { "products", "banking/2026-12-24", "banking/2026-12-24/clues" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync(address, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostAsJsonAsync("sales", Array.Empty<Sale>(), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_wrong_key_or_another_tills_key_is_turned_away()
    {
        var one = await sql.KeyAsync("K1", 1);
        var two = await sql.KeyAsync("K1", 2);

        Assert.Equal(HttpStatusCode.OK, await TryAsync(one));
        Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync(one with { Key = two.Key }));
        Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync(one with { Key = "" }));
        Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync(one with { Id = int.MaxValue }));
    }

    [Fact]
    public async Task Blocking_a_till_stops_that_till_only_and_cancels_its_unused_code()
    {
        var one = await sql.KeyAsync("K2", 1);
        var two = await sql.KeyAsync("K2", 2);
        var code = await sql.Tills.NewCodeAsync("K2", 1, "test");

        await sql.Tills.BlockAsync("K2", 1, "test");

        Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync(one));
        Assert.Equal(HttpStatusCode.OK, await TryAsync(two));
        Assert.Null(await sql.Tills.EnrolAsync(code));
    }

    [Fact]
    public async Task A_code_used_ten_times_at_once_gives_one_key()
    {
        var code = await sql.Tills.NewCodeAsync("K3", 1, "test");
        var keys = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => sql.Tills.EnrolAsync(code)));
        Assert.Equal(HttpStatusCode.OK, await TryAsync(Assert.Single(keys, k => k is not null)!));
    }

    [Fact]
    public async Task Making_a_new_code_cancels_the_one_before()
    {
        var first = await sql.Tills.NewCodeAsync("K8", 1, "test");
        var second = await sql.Tills.NewCodeAsync("K8", 1, "test");
        Assert.Null(await sql.Tills.EnrolAsync(first));
        Assert.NotNull(await sql.Tills.EnrolAsync(second));
    }

    [Fact]
    public async Task Blocking_and_setting_up_at_the_same_moment_do_not_stop_each_other()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        for (var i = 0; i < 100; i++)
        {
            var code = await sql.Tills.NewCodeAsync("K9", 1, "test");
            var enrolling = sql.Tills.EnrolAsync(code);
            await Task.WhenAll(enrolling, sql.Tills.BlockAsync("K9", 1, "test"));

            // Whichever went first, the till ends up blocked, or with a key that works.
            var blocked = await db.ExecuteScalarAsync<bool>("select cast(case when blocked_at is null then 0 else 1 end as bit) from dbo.tills where store = 'K9' and till = 1");
            Assert.True(blocked || await enrolling is { } key && await TryAsync(key) == HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Missing_values_are_turned_away()
    {
        using var api = await sql.TillClientAsync("K10");
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync("tills/enrol", new { code = (string?)null }, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PutAsJsonAsync("tills/status", new { version = (string?)null, waiting = 0, refused = 0 }, Cancel)).StatusCode);
    }

    [Fact]
    public async Task An_old_code_does_not_work()
    {
        var code = await sql.Tills.NewCodeAsync("K4", 1, "test");
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("update dbo.tills set code_expires_at = dateadd(second, -1, sysutcdatetime()) where store = 'K4'");
        Assert.Null(await sql.Tills.EnrolAsync(code));
    }

    [Fact]
    public async Task A_till_cannot_send_sales_for_another_store_or_till()
    {
        using var api = await sql.TillClientAsync("K95");
        Sale Sale(string store, int till) => new(Guid.NewGuid(), store, till, DateOnly.FromDateTime(DateTime.UtcNow), DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine("1", "T-shirt", 1, 8m)]);

        var response = await api.PostAsJsonAsync("sales", new[] { Sale("K95", 1), Sale("K95", 2), Sale("K96", 1) }, Cancel);

        var replies = await response.Content.ReadFromJsonAsync<List<SaleReply>>(SqlServer.Json, Cancel);
        Assert.Equal([SaleResult.Stored, SaleResult.Invalid, SaleResult.Invalid], replies!.Select(r => r.Result).Order());
    }

    [Fact]
    public async Task Head_office_sees_what_a_till_reports()
    {
        using var api = await sql.TillClientAsync("K7");
        (await api.PutAsJsonAsync("tills/status", new TillStatus("1.2.3", 4, 1), Cancel)).EnsureSuccessStatusCode();
        await using var db = new SqlConnection(sql.ConnectionString);
        Assert.Equal(("1.2.3", 4, 1), await db.QuerySingleAsync<(string, int, int)>("select version, waiting, refused from dbo.tills where store = 'K7' and last_seen_at is not null"));
    }
}
