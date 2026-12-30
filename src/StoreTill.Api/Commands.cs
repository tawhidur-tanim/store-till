using StoreTill.Api.Data;
using StoreTill.Api.Support;

namespace StoreTill.Api;

public static class Commands
{
    private const string Usage = """
        The commands are:
          update-database
          check-totals
          code <store> <till>
          person <store> <name> Cashier|Manager
          account <name> Support|Admin
          remove-account <name>
        """;

    public static async Task<bool> RunCommandAsync(this WebApplication app, string[] args)
    {
        var tills = app.Services.GetRequiredService<TillRepository>();
        switch (args)
        {
            case ["update-database"]:
                await app.Services.GetRequiredService<DatabaseSetup>().CreateAsync();
                break;

            case ["check-totals"]:
                await CheckTotalsAsync(app.Services.GetRequiredService<IDailyTotalsRepository>());
                break;

            // code 0116 1: a set-up code for store 0116, till 1
            case ["code", var store, var till] when int.TryParse(till, out var number) && number > 0:
                if (IsStoreCode(store))
                    Console.WriteLine(await tills.NewCodeAsync(store, number, "Command line"));
                else
                    Answer(false, "A store code is 1 to 10 letters, digits or hyphens.");
                break;

            // person 0116 Sam Cashier: prints their number and PIN
            case ["person", { Length: > 0 and <= 10 } store, { Length: > 0 and <= 100 } name, "Cashier" or "Manager"]:
                await AddPersonAsync(app.Services, store, name, args[3]);
                break;

            case ["account", var name, var role]:
                var account = await SupportSetup.AddAccountAsync(app.Services, name, role);
                Answer(account.Problem is null, account.Problem ?? account.Password!);
                break;

            case ["remove-account", var leaver]:
                var removal = await SupportSetup.RemoveAccountAsync(app.Services, leaver);
                Answer(removal.Problem is null, removal.Problem ?? $"Removed {leaver}.");
                break;

            // Anything that isn't an option, so a mistyped command doesn't start the API.
            case [var word, ..] when !word.StartsWith('-'):
                Answer(false, Usage);
                break;

            default:
                return false;
        }
        return true;
    }

    private static async Task CheckTotalsAsync(IDailyTotalsRepository totals)
    {
        var wrong = 0;
        await totals.CheckAsync(fix =>
        {
            wrong += fix.Rows;
            Console.WriteLine(fix);
        });
        Console.WriteLine(wrong == 0 ? "The daily totals are right." : $"Put right {wrong} daily totals.");
    }

    private static async Task AddPersonAsync(IServiceProvider services, string store, string name, string role)
    {
        if (!await services.GetRequiredService<TillRepository>().HasStoreAsync(store))
        {
            Answer(false, $"There are no tills in store {store}. Make a set-up code for one first.");
            return;
        }
        var added = await services.GetRequiredService<ShopStaffRepository>().AddAsync(store, name, role == "Manager", "Command line");
        Answer(true, $"{name}, {role.ToLowerInvariant()}: number {added.Number}, PIN {added.Pin}");
    }

    private static bool IsStoreCode(string text) =>
        text.Length is > 0 and <= 10 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static void Answer(bool worked, string text)
    {
        Console.WriteLine(text);
        Environment.ExitCode = worked ? 0 : 1;
    }
}
