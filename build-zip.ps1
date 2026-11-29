# Builds the self-contained Windows zip locally: .\build-zip.ps1
# Needs the .NET 10 SDK. Output: OSU-SR-win-x64.zip next to this script.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$publish = Join-Path $PSScriptRoot 'publish'
$zip = Join-Path $PSScriptRoot 'OSU-SR-win-x64.zip'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }

dotnet publish osu.Desktop/osu.Desktop.csproj -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Copy-Item .github/zip-readme/LISEZMOI.txt (Join-Path $publish 'LISEZMOI.txt')
Compress-Archive -Path "$publish/*" -DestinationPath $zip
Write-Host "Done: $zip"
