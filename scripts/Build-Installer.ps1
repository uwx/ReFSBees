<#
.SYNOPSIS
Builds the Native AOT executables and the MSI installer.

.DESCRIPTION
Publishes ReFSBees and the configurator with Native AOT for win-x64, stages them,
and builds installer\bin\x64\Release\ReFSBees-<Version>-x64.msi with WiX.
#>
param(
    [string]$Version = "1.0.0",
    [string]$Stage = (Join-Path $PSScriptRoot "..\stage")
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Stage = [System.IO.Path]::GetFullPath($Stage)

if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Path $Stage | Out-Null

Write-Host "Publishing ReFSBees (Native AOT)..."
dotnet publish (Join-Path $root "ReFSBees\ReFSBees.csproj") -c Release -r win-x64 -p:PublishAot=true -p:DebugType=none -o $Stage
if ($LASTEXITCODE -ne 0) { throw "ReFSBees publish failed." }

Write-Host "Publishing ReFSBees.Configurator (WinUI, Native AOT)..."
dotnet publish (Join-Path $root "ReFSBees.Configurator\ReFSBees.Configurator.csproj") -c Release -r win-x64 -p:PublishAot=true -p:DebugType=none -o $Stage
if ($LASTEXITCODE -ne 0) { throw "Configurator publish failed." }

Get-ChildItem $Stage -Recurse -Include *.pdb | Remove-Item -Force

Write-Host "Building MSI..."
dotnet build (Join-Path $root "installer\ReFSBees.Installer.wixproj") -c Release -p:Version=$Version -p:StageDir=$Stage
if ($LASTEXITCODE -ne 0) { throw "MSI build failed." }

Write-Host "MSI: $(Join-Path $root "installer\bin\x64\Release\ReFSBees-$Version-x64.msi")"
