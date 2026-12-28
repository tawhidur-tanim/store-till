# Store till: specification

A made-up retailer with 500 shops and 2,500 tills. The tills must keep selling when the network fails, head office must end up with every sale a till can still send, exactly once, and support must be able to find out why a till's cash is wrong.

## Parts

| Part | What it does | Built with |
|---|---|---|
| Till | Sells, refunds, prints receipts and checks cash. Works offline. | WPF, SQLite |
| Head office API | Takes batches of sales from all tills. Slows tills down when it is busy, instead of falling over. | ASP.NET Core |
| Database | Keeps every sale and answers support's questions quickly | SQL Server 2019 |
| Load tool | Creates history, plays 2,500 tills at once and checks nothing was lost | C# console |
| Support desk | Shows which tills need help, finds a receipt, explains cash differences and ranks faults | Blazor |

## Rules

1. A till saves a sale on its own disk before it tells the customer it is paid.
2. A sale can be sent many times. It is stored once.
3. A sale is only marked as sent after head office has saved it.
4. Head office never accepts a refund for more than was sold, even if two arrive together. If a till already paid one out offline, it is kept as an exception, counted in that till's cash and shown to support with the reason and amount.
5. One bad sale doesn't hold up the good ones around it. If a whole batch is rejected as invalid (400), the till sends its sales one at a time and sets the bad one aside.
6. When head office is busy, the till says so, keeps selling, and waits as long as it is told plus a random few seconds.
7. Each request carries the till's version. The API supports the current version and the one before.

## When things fail

| What fails | What happens |
|---|---|
| Network or API | The till keeps selling and sends the sales later |
| Reply lost | The till sends the batch again, and nothing is stored twice |
| Disk full | The sale is not shown as paid |
| Till's disk dies | Unsent sales are lost. Support can see when the till last made contact and how many sales were waiting. |
| Wrong clock | Head office flags sales dated more than 5 minutes ahead |
| Receipt printer | The sale is safe and the receipt can be printed again |

Database changes are numbered scripts that add new things before old ones are removed, so old tills keep working.

## Targets to measure

These are goals. The README will only give numbers from real runs, and will say that the tills, API and database shared one laptop, so there was no real network delay.

| Test | Goal |
|---|---|
| History: 80 sales per till per day for 100 days | 20 million sales loaded |
| Four-hour outage on a peak day (240 sales a till): 2,500 tills reconnect at once with 600,000 waiting sales | Cleared in under 10 minutes, nothing lost or stored twice |
| The same, with 1 in 20 replies lost and 1 till in 10 restarted | Same result |
| 1,000 random receipt searches by store, till, date and receipt number, after warm-up | 95% under 100 ms |
| Check the cash of all 2,500 tills for one day | Under 5 seconds |
| One slow query | Timed before and after the fix |

The load tool uses the till's own code for sending, waiting and trying again.

## Order of work

1. The till: sell offline, refund, check cash
2. Batches of sales in one request
3. Rules 4 to 7, and what happens when things fail
4. Azure DevOps pipeline: every push builds and runs all tests against SQL Server
5. Load tool: history, then the outage test
6. Receipts: ESC/POS printer commands, written to a file in tests
7. Support desk in Blazor, with one page that ranks faults by tills affected and money involved
8. PowerShell script that collects a till's log, version and waiting sales
9. Azure: the pipeline deploys the API to App Service and Azure SQL, then checks /health. Secrets stay out of the code.
10. If there is time, a one-screen Android app: scan or type a receipt number and see the sale

## What it leaves out

- Refunds only work on the till that made the sale. Real shops take returns at any branch.
- Card payments happen on a separate terminal. The till only records them.
- All tills share one key.
- The sales and faults are made up.
