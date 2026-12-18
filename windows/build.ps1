# Builds dist\Shellpane-windows-x64.zip: Shellpane.exe (the .NET runtime inside, nothing to install)
# and shellpane-askpass.exe next to it. Needs the .NET 8 SDK (winget install Microsoft.DotNet.SDK.8).
param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$env:AVALONIA_TELEMETRY_OPTOUT = "1"
$root = $PSScriptRoot
$dist = Join-Path $root "dist"
$out = Join-Path $dist "Shellpane"
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }

dotnet publish "$root\src\Shellpane.App" -c $Configuration -r $Runtime -o $out
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# The askpass helper: Native AOT when the C++ build tools are installed (a ~2 MB exe), else a trimmed single file.
$askpass = Join-Path $dist "askpass"
dotnet publish "$root\src\Shellpane.Askpass" -c $Configuration -r $Runtime -o $askpass
if ($LASTEXITCODE) {
    Write-Host "Native AOT isn't available here; publishing the helper as a trimmed single file instead."
    dotnet publish "$root\src\Shellpane.Askpass" -c $Configuration -r $Runtime -o $askpass `
        -p:PublishAot=false -p:SelfContained=true -p:PublishSingleFile=true -p:PublishTrimmed=true
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
Copy-Item (Join-Path $askpass "shellpane-askpass.exe") $out
Get-ChildItem $out -Filter *.pdb | Remove-Item
Copy-Item (Join-Path $root "README.md") (Join-Path $out "README.md")
Copy-Item (Join-Path $root "..\LICENSE") (Join-Path $out "LICENSE.txt")

$zip = Join-Path $dist "Shellpane-windows-x64.zip"
Compress-Archive -Path "$out\*" -DestinationPath $zip -Force
Write-Host "Built $zip"
