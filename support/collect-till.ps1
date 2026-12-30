# Run on a till that has a problem. Puts its log, version and disk space in a zip to send to support.
# Leaves out the sales file and the key, because they hold staff PINs and the till's way in.
param(
    [string]$Folder = "$env:LOCALAPPDATA\StoreTill",
    [string]$Program = "$PSScriptRoot\..\src\StoreTill.Desktop\bin\Debug\net10.0-windows\StoreTill.Desktop.exe",
    [string]$SaveTo = [Environment]::GetFolderPath('Desktop')
)
$ErrorActionPreference = 'Stop'

$logs = Get-ChildItem $Folder -Filter 'till.log*'
if (-not $logs) { throw "There is no till log in $Folder." }

$about = Join-Path $env:TEMP 'till.txt'
$disk = Get-PSDrive (Split-Path $Folder -Qualifier).TrimEnd(':')
$sales = Get-ChildItem $Folder -Filter '*.db' | ForEach-Object { '{0}, {1:N0} KB, last changed {2:dd MMM HH:mm}' -f $_.Name, ($_.Length / 1KB), $_.LastWriteTime }
$version = if (Test-Path $Program) { (Get-Item $Program).VersionInfo.FileVersion } else { 'program not found' }
@(
    "Collected:  $(Get-Date -Format 'dd MMM yyyy HH:mm')"
    "Version:    $version"
    "Windows:    $([Environment]::OSVersion.Version)"
    "Disk free:  $([math]::Round($disk.Free / 1GB, 1)) GB"
    "Sales file: $($sales -join '; ')"
    "Last line:  $(Get-Content (Join-Path $Folder 'till.log') -Tail 1)"
) | Set-Content $about -Encoding utf8

$zip = Join-Path $SaveTo "till-$(Get-Date -Format 'yyyyMMdd-HHmm').zip"
Compress-Archive -Path (@($about) + $logs.FullName) -DestinationPath $zip -Force
Remove-Item $about
Get-Item $zip
