# Builds, tests and packages NetPulse on Windows. Needs the .NET 8 SDK; NSIS for the installer.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Invoke-Checked([scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "Step failed with exit code $LASTEXITCODE" }
}

Invoke-Checked { dotnet run --project tests/NetPulse.Tests -c Release }

Remove-Item dist -Recurse -Force -ErrorAction SilentlyContinue
Invoke-Checked {
    dotnet publish src/NetPulse.App -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/app
}

# Portable zip: the marker file makes the program keep its data next to itself.
Copy-Item dist/app dist/portable -Recurse
Set-Content dist/portable/portable.txt "Portable mode: data is stored in the data folder next to NetPulse.exe."
Compress-Archive dist/portable/* dist/NetPulse-portable.zip

$makensis = (Get-Command makensis -ErrorAction SilentlyContinue).Source
if (-not $makensis) {
    $candidate = "${env:ProgramFiles(x86)}\NSIS\makensis.exe"
    if (Test-Path $candidate) { $makensis = $candidate }
}
if ($makensis) {
    Invoke-Checked { & $makensis "/DPAYLOAD=$PSScriptRoot\dist\app" "/DOUTFILE=$PSScriptRoot\dist\NetPulse-Setup.exe" installer\NetPulse.nsi }
} else {
    Write-Warning "NSIS not found, so no installer was made. Install it from https://nsis.sourceforge.io and run again."
}
Write-Host "Done. See the dist folder."
