# Store till: specification

A made-up retailer with 500 shops and 2,500 tills. The tills must keep selling when the network fails, head office must end up with every sale a till can still send, exactly once, and support must be able to find out why a till's cash is wrong.

## Parts

| Part | What it does | Built with |
|---|---|---|
| Till | Sells, refunds, prints receipts and checks cash. Works offline. | WPF, SQLite |
| Head office API | Takes batches of sales from all tills. Slows tills down when it is busy, instead of falling over. | ASP.NET Core |
| Database | Keeps every sale and answers support's questions quickly | SQL Server 2019 |
| Load tool | Creates history, plays 2,500 tills at once and checks nothing was lost | C# console |
| Support desk | Shows which tills need help, finds a receipt, explains cash differences, adds up a shop's day, reports sales and looks after stock | Blazor |

## How it is put together

In the API, endpoints check the request, services hold the rules and stores run the SQL. The support page's reports have their own SQL in `TillReport`, `SalesReport` and `StockReport`. In the till, the window binds to view models, which use the local store, head office and the printer through interfaces.

`tests/StoreTill.UnitTests` tests the services and view models with fakes (`dotnet test tests/StoreTill.UnitTests`). `tests/StoreTill.Tests` runs everything against a real SQL Server.

## Sales report

Sales for one shop or all of them, between two dates up to a year apart: the totals, each day, the best and worst sellers, the shops in order, and one shop's day by the hour.

Adding up every sale is too slow for that, so `dbo.daily_items` keeps what each shop sold of each item each day, with refunds taken off. It is kept right like this:

- It is added to in the same transaction as the sales and refunds, only for those that were really new.
- A save locks the rows it is about to change, or the gap where they will go, so two tills can't both add the first sale of an item.
- At 2 in the morning the API compares it with the sales, for every shop and day that had sales arrive in the last week, puts right what is wrong and logs it. `check-totals` does the same from the command line.
- `fill-totals` adds the sales that were there before the table. It does a day at a time, and uploads wait while that day is added.

Refunds head office couldn't accept are not in it. The hours and the refund total come from the sales themselves.

## Stock

One row for each shop and item: the last count and everything after it. Until an item is counted it has no row and shows "Not counted yet". A sale changes it in the same transaction that saves the sale, so a sale sent twice comes off once. A till never refuses a sale over stock, so it can go below zero. There is no list of stock changes: they can be read back from the sales, counts and deliveries.

**After the count.** A sale or refund happened at the earlier of the till's time and the time head office received it. It changes stock only if that is later than the time the item was counted. At the same time or earlier, the count already saw it. A delivery changes stock only if it arrived later than the count. A count replaces an item's count only if it was made at the same time or later.

**Lock order.** Everything that changes a shop's sales or stock does it in one transaction and takes these in this order, so two of them can't end up waiting for each other:

1. The shop's lock (`sp_getapplock`). After 5 seconds the till is told to try again.
2. `sales`, or for a count or delivery the form's own tables
3. `sale_lines`, or the form's lines
4. `stock`
5. `daily_items`

| What happens | Shop lock | What it does to stock |
|---|---|---|
| Sales upload | yes | Takes off each new sale that happened after the item's count |
| Refund | yes | Adds it back if it went back on the shelf and happened after the count. Damaged, or a till that doesn't say: nothing |
| Refund that can't be accepted | yes | Nothing. The item is listed to be counted again, unless it was damaged |
| The same refund accepted later | yes | As a refund, using the time it first arrived |
| Count | yes | Sets it to the number counted, less sales and plus deliveries and returns after that time |
| Delivery | yes | Adds it if it arrived after the count. A delivery note is booked once for a shop |

A big batch is saved in parts of at most 200 sales or 2,000 lines, each holding the lock by itself, so one till can't keep the rest of its shop waiting. A real batch is one part.

**Pages.** Support staff can look at everything. Only an admin can count or book in a delivery, and both keep who did it. A form carries its own id, so sending it twice does nothing. An item's history is worked out again from the sales, counts and deliveries, and ends on the number in stock. Low stock is a simple average: what was sold, less returns, in the last 28 days, and an order that brings the shelf up to 14 days of it.

The nightly check and `fill-totals` don't take the shop's lock. They only lock `daily_items`, and read sales without locking them.

## Rules

1. A till saves a sale on its own disk before it tells the customer it is paid.
2. A sale can be sent many times. It is stored once.
3. A sale is only marked as sent after head office has saved it.
4. Head office never accepts a refund for more than was sold, even if two arrive together. If a till already paid one out offline, it is kept as an exception, counted in that till's cash and shown to support with the reason and amount.
5. One bad sale doesn't hold up the good ones around it. If a whole batch is rejected as invalid (400), the till sends its sales one at a time and sets the bad one aside. Support sees why head office refused a sale it could read.
6. When head office is busy, the till says so, keeps selling, and waits as long as it is told, up to ten minutes, plus a random few seconds.
7. Every five minutes a till reports its version, its time and how many sales are waiting or were refused.
8. A till can only send its own sales, and only sees its own store's cash. Head office takes the store and till from the key, not from what the till says.

## Signing in

**Tills.** An admin makes a code that works once, for a day. A new till's first code comes from the command line. Making another code cancels the one before. The till swaps it for its own key and keeps the key encrypted with Windows. SQL Server only holds a hash of it. An admin can block one till without touching the others.

**Head office staff.** ASP.NET Core Identity, with a name, a password and a cookie. Five wrong passwords lock the account for 15 minutes. Support can look. Admin can also make codes, block tills, change a shop's staff, count stock and book in deliveries, and each time is recorded with the person's name. There is no sign-up page and no default password.

**Shop staff.** A staff number and a six-digit PIN. The till keeps its own store's list, so this works offline. Five wrong PINs lock that number for five minutes, even if the till is restarted. Every refund needs a manager's PIN, even when a manager is signed in, and the sale keeps who sold it and who approved it.

A PIN records whose number was used, and no more than that. Someone who controls the till's PC could copy the staff list and guess six digits, or change the file. Head office trusts what the till says about its staff, so it is the till's key, and blocking it, that protects head office.

**Why there is no separate sign-in server.** One API and one support page don't need one. If more systems shared the same staff accounts, Microsoft Entra ID would be the next step.

## Receipts

The till numbers its sales 1, 2, 3 and prints the store, till and number on each receipt. The number goes to head office with the sale, so support can find it from the receipt and the day. The id is still what stops a sale being stored twice, because the numbers start again if a till's file is lost.

## When things fail

| What fails | What happens |
|---|---|
| Network or API | The till keeps selling and sends the sales later |
| Fault in the till itself | It says "Till problem, call support" and not "Offline", writes the fault to `till.log`, and tries again. Sales stay on the till until they are sent |
| Reply lost | The till sends the batch again, and nothing is stored twice |
| Disk full | The sale is not shown as paid |
| Till's disk dies | Unsent sales are lost. Support can see when the till last made contact and how many sales were waiting. |
| Wrong clock | The till won't sell or refund while its year is before 2020. Support shows "Clock wrong" when a till's clock is more than 5 minutes out, and counts a day's sales dated more than 5 minutes ahead. Stock goes by the earlier of the till's time and head office's, so a slow till clock can leave a sale out of stock that should come off |
| Receipt printer | The sale is safe and the receipt can be printed again |

Database changes are numbered scripts that add new things before old ones are removed, so old tills keep working. The API supports the current version of the till and the one before.

## Targets

These were the goals. The README gives the numbers from real runs. The tills, API and database shared one laptop, so there was no real network delay.

| Test | Goal |
|---|---|
| History: 80 sales per till per day for 100 days | 20 million sales loaded |
| Four-hour outage on a peak day (240 sales a till): 2,500 tills reconnect at once with 600,000 waiting sales | Cleared in under 10 minutes, nothing lost or stored twice |
| The same, with 1 in 20 replies lost and 1 till in 10 restarted | Same result |
| 1,000 random receipt searches by store, till, date and receipt number, after warm-up | 95% under 100 ms |
| Check the cash of all 2,500 tills for one day | Under 5 seconds |
| One slow query | Timed before and after the fix |

The load tool uses the till's own code for sending, waiting and trying again.

## What is built

1. The till: sell offline, refund, check cash
2. Batches of sales in one request
3. Rules 4 to 7, and what happens when things fail
4. Azure DevOps pipeline: every push to main builds and runs all tests against SQL Server
5. Load tool: history, then the outage test
6. Receipts: ESC/POS printer commands, written to a file
7. Support desk in Blazor: tills that need help, receipt search, cash differences and the end of day page
8. PowerShell script that collects a till's log, version and disk space
9. Sales report, with a table of daily totals and a nightly check
10. Stock kept right with every sale, refund, count and delivery
11. Stock pages: what a shop has, an item's last 30 days, counts, deliveries and low stock

## Planned next

If there is time: VAT on receipts, deploying to Azure, and a one-screen Android app to look up a receipt.

## What it leaves out

- Refunds only work on the till that made the sale. Real shops take returns at any branch.
- A till that has never had a staff list has to reach head office once before anyone can sign in. Someone taken off the list can still use a till that is offline, or one they are already signed in on.
- Card payments happen on a separate terminal. The till only records them.
- The sales and faults are made up.
