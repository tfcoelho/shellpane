# Builds dist\Shellpane (and a zip of it): Shellpane.exe with the .NET runtime beside it, nothing to install,
# and shellpane-askpass.exe. Needs the .NET 8 SDK (winget install Microsoft.DotNet.SDK.8).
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

# The askpass helper: Native AOT when the C++ build tools are installed (a ~2 MB exe), else a small exe that uses the
# runtime already in the app's folder.
$askpass = Join-Path $dist "askpass"
dotnet publish "$root\src\Shellpane.Askpass" -c $Configuration -r $Runtime -o $askpass
if ($LASTEXITCODE) {
    Write-Host "Native AOT isn't available here; publishing the helper to share the app's runtime instead."
    dotnet publish "$root\src\Shellpane.Askpass" -c $Configuration -r $Runtime -o $askpass `
        -p:PublishAot=false -p:SelfContained=true -p:PublishReadyToRun=true
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
Copy-Item (Join-Path $askpass "shellpane-askpass.*") $out
Get-ChildItem $out -Filter *.pdb | Remove-Item
Copy-Item (Join-Path $root "README.md") (Join-Path $out "README.md")
Copy-Item (Join-Path $root "..\LICENSE") (Join-Path $out "LICENSE.txt")

$zip = Join-Path $dist "Shellpane-windows-x64.zip"
Compress-Archive -Path "$out\*" -DestinationPath $zip -Force
Write-Host "Built $zip"
