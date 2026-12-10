$ErrorActionPreference = 'Stop'

# Public builds use the .NET SDK on PATH. AWR7PLUS_DOTNET can point at a private SDK
# without embedding a developer-specific path in the repository.
$dotnet = if (-not [string]::IsNullOrWhiteSpace($env:AWR7PLUS_DOTNET)) { $env:AWR7PLUS_DOTNET } else { 'dotnet' }

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$solution = Join-Path $root 'AWR7Plus.sln'
$project = Join-Path $root 'src\AWR7Plus\AWR7Plus.csproj'
$output = Join-Path $root 'publish'

# Keep the displayed version, assembly version and manifest generated from version.json.
& (Join-Path $root 'bump-version.ps1') -Mode Sync
if (-not $?) { throw 'Version sync failed.' }

& $dotnet build $solution -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

& $dotnet publish $project -c Release -o $output
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

Write-Host "AWR7+ published to: $output"
