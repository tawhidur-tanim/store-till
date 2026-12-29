using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.UnitTests;

public class ReadTests
{
    // What SqlClient throws when a read is cancelled. SqlException has no constructor to call.
    public static TheoryData<Exception> Failures => new()
    {
        (SqlException)RuntimeHelpers.GetUninitializedObject(typeof(SqlException)),
        new InvalidOperationException("Operation cancelled by user.")
    };

    [Theory]
    [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
    public async Task A_read_that_was_cancelled_says_so(Exception failure)
    {
        var gone = new CancellationToken(canceled: true);

        await Assert.ThrowsAsync<OperationCanceledException>(() => Sql.OrCancelled(Task.FromException<int>(failure), gone));
    }

    [Theory]
    [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
    public async Task A_read_that_failed_by_itself_is_still_an_error(Exception failure)
    {
        var problem = await Record.ExceptionAsync(() => Sql.OrCancelled(Task.FromException<int>(failure), TestContext.Current.CancellationToken));

        Assert.Same(failure, problem);
    }
}
