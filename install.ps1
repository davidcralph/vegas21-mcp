# Builds the VEGAS extension and copies it to the per-user extensions folder.
# VEGAS loads extensions only at startup, and locks the DLL while running: close VEGAS first.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if (Get-Process vegas* -ErrorAction SilentlyContinue) {
    throw "VEGAS is running. Close it first: it locks the extension DLL and only loads extensions at startup."
}

dotnet build "$root\extension\VegasMcpBridge.csproj" -c Release
if ($LASTEXITCODE) { throw "Build failed" }

$dest = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Vegas Application Extensions'
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$root\extension\bin\Release\net48\VegasMcpBridge.dll" $dest -Force
Write-Host "Installed to $dest\VegasMcpBridge.dll"

$ErrorActionPreference = 'Continue'  # uv reports progress on stderr
Push-Location "$root\server"
uv sync
Pop-Location
if ($LASTEXITCODE) { throw "uv sync failed" }
Write-Host "Done. Start VEGAS Pro 21, then check Tools > Extensions > MCP Bridge Status."
