# Store till

A shop till that keeps selling when the network is down. Head office saves each sale once, even if it is sent twice.

C#, WPF, ASP.NET Core, Blazor, SQL Server and SQLite. The shops and sales are made up.

![The till's sell page](docs/sell.png)

## How it works

```mermaid
flowchart LR
    subgraph shop [Shop]
        local[(SQLite)] <--> till[WPF till]
    end
    subgraph office [Head office]
        api[API] <--> db[(SQL Server)]
        db <--> support[Blazor support pages]
    end
    till <-- sales, prices, staff --> api
```

When the network drops:

```mermaid
sequenceDiagram
    participant T as Till
    participant H as Head office
    T->>T: Save the sale
    T--xH: Send it (no network)
    Note over T: Keeps selling
    T->>H: Send what is waiting
    H--xT: Reply gets lost
    T->>H: Send again
    H->>T: Already have it
```

## When the cash is wrong

The till lists the entries that could explain it, and support sees the same list.

<img src="docs/cash.png" alt="Cash check on the till" width="57%"> <img src="docs/support.png" alt="The same till on the support page" width="41%">

Head office can also see each shop's stock:

<img src="docs/stock.png" alt="A shop's stock" width="70%">

## Speed

500 shops and 2,500 tills, all on one laptop.

| Test | Result |
|---|---|
| 2,500 tills send 600,000 waiting sales at once | about a minute and a half, none lost or doubled |
| Find a receipt among 20 million sales | under 2 ms, 95% of the time |
| Best sellers for one shop, 30 days | 80 ms from the sales, 5 ms from daily totals |

## Problems I fixed

- **Two refunds at once blocked each other.** Each shop's refunds are now saved one at a time.
- **Loading 20 million test sales got slower as the table grew.** The load now drops the index on sale ids first and builds it again at the end.
- **One shop's report added up every sale.** It now reads a table of daily totals: 27 pages instead of about 110,000. The queries are in [report-plans.sql](docs/report-plans.sql).

## Run it

You need Windows, the .NET 10 SDK, and SQL Server on localhost with `sqlcmd`.

```powershell
.\start.ps1 -Demo
```

The first time, it prints a set-up code and two staff to sign in with. Press O in the PowerShell window to cut the till off, and again to bring it back.

More on running and testing it is in [docs/running.md](docs/running.md), and the design is in [docs/spec.md](docs/spec.md).
