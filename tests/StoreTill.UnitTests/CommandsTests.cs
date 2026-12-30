using Microsoft.AspNetCore.Builder;
using StoreTill.Api;
using StoreTill.Api.Data;

namespace StoreTill.UnitTests;

public class CommandsTests
{
    [Fact]
    public async Task An_unknown_command_does_not_start_the_API()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRepositories("Server=none");
        await using var app = builder.Build();

        Assert.True(await app.RunCommandAsync(["remove-staff", "sam"]));
        // The command marks the whole process as failed.
        Environment.ExitCode = 0;
    }
}
