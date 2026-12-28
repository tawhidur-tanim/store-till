# Store till

A shop till that keeps selling when the network is down, and a head office API that ends up with every sale exactly once. When the cash in a till is wrong, it lists the sales that could explain it.

C#, WPF, ASP.NET Core, SQL Server and SQLite. The shops, sales and mistakes are all made up.

![Cash check: the till is £28 short, and two entries would explain it](docs/cash.png)

## How it works

- The till saves each sale in its own SQLite file before it says "paid", then sends it to head office. If it can't, it tries again later.
- The till makes the id of each sale, so head office can tell when the same sale is sent twice.
- Sales go up in batches. Each sale gets its own answer, so one bad sale doesn't hold up the rest.
- When too many tills send at once, the API tells some of them to wait instead of slowing down for everyone.
- Two refunds of the same item can't both be accepted, even if they arrive together.

The full plan is in [docs/spec.md](docs/spec.md).

## Tested at size

500 shops and 2,500 tills, all on one laptop with SQL Server 2019. The tills, API and database shared the machine, so there was no real network delay.

| Test | Result |
|---|---|
| Load 100 days of history, 20 million sales | 8 minutes |
| 2,500 tills come back online together with 600,000 waiting sales | All in after 76 seconds |
| Lost, stored twice or changed on the way | None |
| Add up one day's cash for all 2,500 tills | About 0.12 seconds |

In the second test, 1 reply in 20 was lost on purpose and 250 tills were restarted. Afterwards every sale on the tills was compared with SQL Server.

## Two problems it found

**Refunds blocked each other.** Two refunds arriving together each waited for the other, and SQL Server had to stop one. Now a refund locks its original sale first, and readers no longer wait for writers.

**Loading slowed down as the table grew.** Sale ids are random, so each new one landed in a different part of the index. The load now drops that index first and builds it at the end.

## Run it

You need Windows, .NET 9 and SQL Server on localhost.

```powershell
.\start.ps1 -Demo
```

This builds everything, creates the `store_till` database, adds a made-up day and opens the till. Barcodes to try: 5000000000017 and 5000000000024. On the cash check, enter 28 pounds less than the expected cash it prints.

Tests use their own database, `store_till_test`:

```powershell
dotnet test
```
