# Starts the API and the till. Add -Demo to load a made-up day of sales first, or -NewCode if the till has to be set up again.
param([switch]$Demo, [switch]$NewCode)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (Get-NetTCPConnection -LocalPort 5230 -State Listen -ErrorAction SilentlyContinue) { throw 'Something else is using port 5230.' }
if (Get-Process StoreTill.Desktop -ErrorAction SilentlyContinue) { throw 'The till is already open. Close it first.' }

dotnet build -v q
if ($LASTEXITCODE) { exit 1 }

function Start-Api { Start-Process dotnet 'run --no-build --project src/StoreTill.Api' -PassThru -WindowStyle Hidden }
function Stop-Api { if (-not $api.HasExited) { taskkill /PID $api.Id /T /F | Out-Null; $api.WaitForExit() } }

$api = Start-Api
try {
    foreach ($i in 1..30) {
        try { Invoke-RestMethod http://localhost:5230/health | Out-Null; break } catch { Start-Sleep 1 }
        if ($i -eq 30) { throw 'The API did not start. Is SQL Server running?' }
    }
    $key = "$env:LOCALAPPDATA/StoreTill/till.key"
    if ($NewCode -and (Test-Path $key)) { Move-Item $key "$key.old" -Force }
    $commands = @()
    if (-not (Test-Path $key)) { $commands += 'code 0116 1' }
    if ((sqlcmd -S localhost -d store_till -E -C -h -1 -Q "set nocount on; select count(*) from dbo.shop_staff where store = '0116' and left_at is null").Trim() -eq '0') {
        $commands += 'person 0116 Sam Cashier', 'person 0116 Alex Manager'
    }
    if ($commands) { Write-Host 'To set up and sign in to store 0116, till 1:' }
    foreach ($command in $commands) {
        dotnet run --project src/StoreTill.Api --no-build -- $command.Split(' ') | Select-Object -Last 1
        if ($LASTEXITCODE) { throw "This did not work: $command. If the database is new and the till was set up before, run .\start.ps1 -NewCode" }
    }
    if ($Demo) {
        sqlcmd -S localhost -d store_till -E -C -I -b -f 65001 -i db/demo.sql
        if ($LASTEXITCODE) { throw 'The demo day did not load.' }
    }
    $till = Start-Process "src/StoreTill.Desktop/bin/Debug/net10.0-windows/StoreTill.Desktop.exe" -PassThru
    Write-Host 'Press O to take head office offline, and O again to bring it back.'
    while (-not $till.HasExited) {
        Start-Sleep -Milliseconds 300
        if ([Console]::IsInputRedirected -or -not [Console]::KeyAvailable -or [Console]::ReadKey($true).Key -ne 'O') { continue }
        if ($api.HasExited) {
            $api = Start-Api
            Write-Host 'Head office is coming back.'
        }
        else {
            Stop-Api
            Write-Host 'Head office is offline.'
        }
    }
}
finally {
    Stop-Api
}
