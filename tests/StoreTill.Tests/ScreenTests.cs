using StoreTill.Client;

namespace StoreTill.Tests;

/// <summary>What the till's screen needs that doesn't need head office.</summary>
public sealed class ScreenTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void Light_or_dark_is_remembered()
    {
        var file = Path.Combine(_folder, "theme.txt");
        var theme = new ThemeViewModel(file);
        Assert.False(theme.Dark);

        theme.ToggleCommand.Execute(null);

        Assert.True(new ThemeViewModel(file).Dark);
        theme.ToggleCommand.Execute(null);
        Assert.False(new ThemeViewModel(file).Dark);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
