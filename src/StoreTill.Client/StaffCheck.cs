using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public record WrongPins(int Count, DateTimeOffset Last);

/// <summary>The person signing in, or else what to tell them.</summary>
public record PinCheck(StaffMember? Person, string Problem = "");

/// <summary>Checks a staff number and PIN against the list on this till, so it works offline.</summary>
public class StaffCheck(ILocalSales sales, TimeProvider clock)
{
    private const int Tries = 5;
    private static readonly TimeSpan LockedFor = TimeSpan.FromMinutes(5);

    public PinCheck Check(string number, string pin)
    {
        try
        {
            if (!int.TryParse(number, out var n) || sales.FindStaff(n) is not { } person)
                return new(null, sales.HasStaff() ? "That number and PIN don't match." : "This till has no staff list. Check it is online, or call support.");

            // Kept on disk, so restarting the till doesn't give more tries.
            var wrong = sales.WrongPins(n);
            // One dated far ahead was made while the clock was fast, and would last until then.
            var now = clock.GetUtcNow();
            if (wrong is not null && (wrong.Last + LockedFor < now || wrong.Last > now + LockedFor))
                wrong = null;
            if (wrong?.Count >= Tries)
                return new(null, "Too many wrong PINs. Wait five minutes.");

            if (!Pin.Matches(pin, person.PinHash))
            {
                sales.SaveWrongPins(n, new WrongPins((wrong?.Count ?? 0) + 1, now));
                return new(null, "That number and PIN don't match.");
            }
            sales.SaveWrongPins(n, null);
            return new(person);
        }
        catch (SqliteException)
        {
            return new(null, "This till can't read its staff list. Call support.");
        }
    }
}
