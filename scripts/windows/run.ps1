# Build the .NET app, replace any running instance, and launch the fresh build.
$ErrorActionPreference = "Stop"
$repo = Split-Path (Split-Path $PSScriptRoot)

# Before the build: an instance running from this checkout locks the DLLs the
# build has to replace. Instances from elsewhere go too: the single-instance
# guard makes a second launch defer to the running one and exit, so killing it
# (not just signaling) matters. The assembly is QuickProtect.dll, so the process
# name is "QuickProtect".
$running = Get-Process "QuickProtect" -ErrorAction SilentlyContinue
if ($running) {
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 10
}

& (Join-Path $PSScriptRoot "build.ps1")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet run --project (Join-Path $repo "dotnet\src\QuickProtect.App") --no-build
