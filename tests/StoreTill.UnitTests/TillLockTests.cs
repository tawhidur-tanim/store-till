using StoreTill.Client;

namespace StoreTill.UnitTests;

public class TillLockTests
{
    [Fact]
    public void Only_one_till_can_be_open_on_a_folder()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var other = Directory.CreateTempSubdirectory().FullName;

        using (var open = TillLock.Claim(folder))
        {
            Assert.NotNull(open);
            Assert.Null(TillLock.Claim(folder));
            using var another = TillLock.Claim(other);
            Assert.NotNull(another);
        }

        using (var again = TillLock.Claim(folder))
            Assert.NotNull(again);
        Directory.Delete(folder, true);
        Directory.Delete(other, true);
    }
}
