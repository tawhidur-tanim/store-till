# Running it

## Demo

- Barcodes: 5000000000017 and 5000000000024.
- Cash check: enter £28 less than the expected cash it prints.

## Support pages

Keep the till open, because the API stops when it closes. In a second window in this folder, make an account. The password is printed once.

```powershell
dotnet run --no-build --project src/StoreTill.Api -- account sam Admin
```

Sign in at http://localhost:5230/support. In the demo, open Stock and type 0116: bath towels are running low.

## Https

A till needs https unless head office is on the same PC. Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` only when the API can be reached through the proxy alone.

## Tests

```powershell
# quick, no database
dotnet test tests/StoreTill.UnitTests

# all but the window test, using store_till_test
dotnet test

# the real till window, using store_till_window
dotnet test --project tests/StoreTill.WindowTests --explicit only
```

## Updating a database

```powershell
dotnet build
dotnet run --no-build --project src/StoreTill.Api -- update-database
```

## A till with a problem

`support\collect-till.ps1` zips its log, version and disk space onto the desktop.
