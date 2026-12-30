using StoreTill.Api.Data;
using StoreTill.Api.Support;

namespace StoreTill.Api;

public static class Commands
{
    public static async Task<bool> RunCommandAsync(this WebApplication app, string[] args)
    {
        var tills = app.Services.GetRequiredService<Tills>();
        switch (args)
        {
            case ["update-database"]:
                await app.Services.GetRequiredService<DatabaseSetup>().CreateAsync();
                break;

            case ["check-totals"]:
                var wrong = 0;
                await app.Services.GetRequiredService<DailyTotals>().CheckAsync(fix =>
                {
                    wrong += fix.Rows;
                    Console.WriteLine(fix);
                });
                Console.WriteLine(wrong == 0 ? "The daily totals are right." : $"Put right {wrong} daily totals.");
                break;

            case ["fill-totals"]:
                var days = await app.Services.GetRequiredService<DailyTotals>().FillAsync(day => Console.WriteLine($"{day:dd MMM yyyy}"));
                Console.WriteLine($"Filled the daily totals for {days} days.");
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
                if (!await tills.HasStoreAsync(store))
                {
                    Answer(false, $"There are no tills in store {store}. Make a set-up code for one first.");
                    break;
                }
                var staff = app.Services.GetRequiredService<ShopStaff>();
                var added = await staff.AddAsync(store, name, args[3] == "Manager", "Command line", await staff.LastNumberAsync(store));
                Answer(added is not null, added is null ? "Someone else was added at the same time. Try again." : $"{name}, {args[3].ToLowerInvariant()}: number {added?.Number}, PIN {added?.Pin}");
                break;

            case ["staff", var name, var role]:
                var account = await SupportSetup.AddStaffAsync(app.Services, name, role);
                Answer(account.Problem is null, account.Problem ?? account.Password!);
                break;

            case ["remove-staff", var leaver]:
                var removal = await SupportSetup.RemoveStaffAsync(app.Services, leaver);
                Answer(removal.Problem is null, removal.Problem ?? $"Removed {leaver}.");
                break;

            case ["code" or "person" or "staff" or "remove-staff" or "update-database" or "check-totals" or "fill-totals", ..]:
                Answer(false, "The command is wrong. They are listed in Commands.cs.");
                break;

            default:
                return false;
        }
        return true;
    }

    private static bool IsStoreCode(string text) =>
        text.Length is > 0 and <= 10 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static void Answer(bool worked, string text)
    {
        Console.WriteLine(text);
        Environment.ExitCode = worked ? 0 : 1;
    }
}
