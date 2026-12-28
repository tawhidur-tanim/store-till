# Starts the API and the till. Add -Demo to load a made-up day of sales first.
param([switch]$Demo)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (Get-NetTCPConnection -LocalPort 5230 -State Listen -ErrorAction SilentlyContinue) { throw 'Something else is using port 5230.' }

dotnet build -v q
if ($LASTEXITCODE) { exit 1 }

$api = Start-Process dotnet 'run --no-build --project src/StoreTill.Api' -PassThru -WindowStyle Hidden
try {
    foreach ($i in 1..30) {
        try { Invoke-RestMethod http://localhost:5230/health | Out-Null; break } catch { Start-Sleep 1 }
        if ($i -eq 30) { throw 'The API did not start. Is SQL Server running?' }
    }
    if ($Demo) {
        sqlcmd -S localhost -d store_till -E -C -I -b -f 65001 -i db/demo.sql
        if ($LASTEXITCODE) { throw 'The demo day did not load.' }
    }
    Start-Process "src/StoreTill.Desktop/bin/Debug/net9.0-windows/StoreTill.Desktop.exe" -Wait
}
finally {
    taskkill /PID $api.Id /T /F | Out-Null
}
