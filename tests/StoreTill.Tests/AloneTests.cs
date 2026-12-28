using System.Net;

namespace StoreTill.Tests;

/// <summary>Tests that would get in the way of the others, so they run by themselves.</summary>
[CollectionDefinition(DisableParallelization = true)]
public class Alone;

[Collection(typeof(Alone))]
public class AloneTests(SqlServer sql)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_so_many_batches_can_be_arriving_at_once()
    {
        using var api = await sql.TillClientAsync("W1");
        var slow = Enumerable.Range(0, 500).Select(_ => new SlowBatch()).ToList();
        var held = slow.Select(batch => api.PostAsync("sales", batch, Cancel)).ToList();
        try
        {
            await Task.WhenAll(slow.Select(b => b.Started.Task));
            await Task.Delay(500, Cancel);

            var extra = new SlowBatch();
            extra.Finish.SetResult();
            var reply = await api.PostAsync("sales", extra, Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), reply.Headers.RetryAfter!.Delta);
        }
        finally
        {
            slow.ForEach(b => b.Finish.SetResult());
            await Task.WhenAll(held);
        }
    }
}
