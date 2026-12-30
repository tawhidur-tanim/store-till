using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillSignInTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task Another_tills_code_changes_nothing()
    {
        var other = await Sql.KeyAsync("T18", 2);
        var code = await Sql.Tills.NewCodeAsync("T18", 2, "test");
        var enrol = new EnrolViewModel(Sql.Client(), new TillKey(0, "T18", 1, ""), new TestLog()) { Code = code };

        await enrol.EnrolCommand.ExecuteAsync(null);

        Assert.Null(enrol.Key);
        Assert.Contains("or for another till", enrol.Message);
        Assert.NotNull(await Sql.Tills.CheckAsync(other.Id, other.Key));
        Assert.NotNull(await Sql.Tills.EnrolAsync(code));
    }

    [Fact]
    public async Task Setting_up_without_a_network_says_so()
    {
        State = NetworkState.Down;
        var enrol = new EnrolViewModel(Sql.Client(new Network(() => State)), null, new TestLog()) { Code = "ANYTHING22" };
        await enrol.EnrolCommand.ExecuteAsync(null);
        Assert.Equal("Head office can't be reached. Try again in a moment.", enrol.Message);
    }

    [Fact]
    public async Task Nobody_signs_out_in_the_middle_of_a_sale()
    {
        var (till, _) = await OpenAsync("T22");
        await till.Sync.RunAsync();
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        Assert.False(till.SignOutCommand.CanExecute(null));
        await till.PayCommand.ExecuteAsync(PaymentMethod.Card);
        Assert.True(till.SignOutCommand.CanExecute(null));
    }
}
