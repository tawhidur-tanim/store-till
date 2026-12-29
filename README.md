# Store till

A shop till that keeps selling when the network is down, and a head office API that ends up with every sale exactly once. When the cash in a till is wrong, it lists the sales that could explain it.

C#, WPF, ASP.NET Core, Blazor, SQL Server and SQLite. The shops, sales and mistakes are all made up.

![The till's sell page, with five items in the basket](docs/sell.png)

## How it works

- The till saves each sale in its own SQLite file before it says "paid", then sends it to head office. If it can't, it tries again later.
- The till makes the id of each sale, so head office can tell when the same sale is sent twice.
- Sales go up in batches. Each sale gets its own answer, so one bad sale doesn't hold up the rest.
- When too many tills send at once, the API tells some of them to wait instead of slowing down for everyone.
- Each till has its own key, so one stolen till can be blocked without touching the others.
- Shop staff sign in with a number and PIN, even offline. A refund needs a manager.
- Support staff sign in to a web page that shows which tills need help and why a till's cash is wrong, adds up a shop's day, and finds a sale by its receipt number.
- A sales report shows one shop or all of them by day and hour, with the best and worst sellers.
- Receipts are written as ESC/POS, the commands most receipt printers use. There is no real printer here, so each one goes to a file.
- Two refunds of the same item can't both be accepted, even if they arrive together.

![Cash check: the till is £28 short, and two entries would explain it](docs/cash.png)

![Support page: the same till, with who did each refund and who approved it](docs/support.png)

## Stock

- Stock comes off as sales arrive, once a shop has counted an item. A sale made before the count changes nothing, even if it arrives afterwards. A refund asks if the item goes back on the shelf or is damaged.
- Head office staff see each shop's stock, an item's last 30 days and what is running low. Admins count stock and book in deliveries.

![A shop's stock: what is on hand, when it was last counted, and which items have not been counted yet](docs/stock.png)

## How it is put together

| Part | Layers, top first |
|---|---|
| Head office API | Endpoints, then services (`SaleService`, `CashService`), then stores (the only code with SQL, apart from the support page's reports) |
| Till | Window, then view models, then the local store, head office and the printer, each behind an interface |

Both are wired up with the built-in dependency injection, so the quick tests can swap the database, network and printer for fakes.

The full plan is in [docs/spec.md](docs/spec.md).

## Tested at size

500 shops and 2,500 tills, all on one laptop with SQL Server 2019. The tills, API and database shared the machine, so there was no real network delay.

| Test | Result |
|---|---|
| Load 100 days of history, 20 million sales, with their daily totals | 15 minutes |
| 2,500 tills come back online together with 600,000 waiting sales | All in after 83 seconds |
| Lost, stored twice or changed on the way | None |
| Find a receipt among 20 million sales, 1,000 random searches | 95% under 2 ms |
| Add up one day's cash for all 2,500 tills | About 0.1 seconds |

In the second test, 1 reply in 20 was lost on purpose and 250 tills were restarted. Afterwards every sale on the tills was compared with SQL Server. Each shop had counted 200 items first, and all 100,000 stock numbers and daily totals matched what the tills sold.

Keeping daily totals and stock slows this down. Run back to back on one database, the code from before them took 70 and 82 seconds, and the code with them 88 and 102, about a quarter longer.

The sales report reads a table of daily totals, one row for each shop, day and item. Without it, it would read every sale. Middle of 20 runs on 22 million sales:

| Report query | Reading every sale | With daily totals |
|---|---|---|
| Best and worst sellers, one shop, 30 days | 315 ms | 5 ms |
| Best and worst sellers, one shop, 100 days | 1.5 s | 16 ms |
| Best and worst sellers, all shops, 30 days | 2.3 s | 0.6 s |
| Best and worst sellers, all shops, 100 days | 8.9 s | 1.1 s |

The table takes 293 MB and adds about 4 ms to saving 200 sales. The page for all shops runs three queries of 0.6 to 0.8 seconds each, so for 30 days they add up to about 2 seconds. The page itself wasn't timed. Filling the table from the old sales took about 2 minutes.

## Three problems it found

**Refunds blocked each other.** Two refunds arriving together each waited for the other, and SQL Server had to stop one. Now the refunds of one store are saved one at a time, and readers no longer wait for writers.

**Loading slowed down as the table grew.** Sale ids are random, so each new one landed in a different part of the index. The load now drops that index first and builds it at the end.

**One shop's report read every shop's sales.** The sales index starts with the day, then the shop, so asking for 30 days made SQL Server go through all the shops. The plan showed 83,520 pages read to find 12,000 sales. Asking for one day at a time brought that down to 362, but the items sold still took 51,000 more. The daily totals start with the shop and need 27 pages for the same ten best sellers. All three queries are in [docs/report-plans.sql](docs/report-plans.sql).

## Run it

You need Windows, the .NET 10 SDK, and SQL Server on localhost with `sqlcmd`.

```powershell
.\start.ps1 -Demo
```

This builds everything, creates the `store_till` database, adds a made-up day and opens the till. The first time, type in the set-up code it prints, then sign in with one of the two staff numbers and PINs. Barcodes to try: 5000000000017 and 5000000000024. On the cash check, enter 28 pounds less than the expected cash it prints.

While the till is open, press O in the PowerShell window to take head office offline. The till keeps selling. Press O again and the waiting sales go up.

If a till has a problem, `support\collect-till.ps1` puts its log, version and disk space in a zip on the desktop.

The API stops when the till closes, so to use the support page keep the till open. Make an account in a second PowerShell window in this folder. It prints the password once. Then sign in at http://localhost:5230/support.

```powershell
dotnet run --no-build --project src/StoreTill.Api -- staff sam Admin
```

With `-Demo`, five items in store 0116 have been counted and one of them delivered, and bath towels are running low. Open Stock and type 0116.

In Development, http://localhost:5230/openapi/v1.json describes what a till can call.

The quick tests use fakes and need no database. They run in under a second once built:

```powershell
dotnet test tests/StoreTill.UnitTests
```

All the tests, including the ones against SQL Server, which use their own database, `store_till_test`:

```powershell
dotnet test
```

One more test works the real till window, from setting it up to selling while head office is down. It uses its own database, `store_till_window`. It opens a window, so it only runs when asked for:

```powershell
dotnet test --project tests/StoreTill.WindowTests --explicit only
```

`update-database` brings an older database up to date. On one that already has sales, `fill-totals` then adds them to the daily totals. It is run once, when the new API is already running, so no sales are missed:

```powershell
dotnet run --no-build --project src/StoreTill.Api -- update-database
dotnet run --no-build --project src/StoreTill.Api -- fill-totals
```
