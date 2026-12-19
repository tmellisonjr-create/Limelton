# Builds the Limelton release package: dist\Limelton-<version>-win-x64.zip
# Self-contained (no .NET install needed on the show PC): Limelton.exe + Help folder + README.txt + LICENSE.txt.
# Usage: powershell -ExecutionPolicy Bypass -File build\package.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = $props.Project.PropertyGroup.Version
$name = "Limelton-$version-win-x64"
$stage = Join-Path $root "dist\$name"
$zip = Join-Path $root "dist\$name.zip"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }

dotnet test (Join-Path $root 'Limelton.slnx') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Tests failed; no package built.' }

dotnet publish (Join-Path $root 'src\Limelton.App\Limelton.App.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $stage
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

Copy-Item (Join-Path $PSScriptRoot 'README.txt') $stage
Copy-Item (Join-Path $PSScriptRoot '..\LICENSE') (Join-Path $stage 'LICENSE.txt')
Compress-Archive -Path $stage -DestinationPath $zip
Get-ChildItem $stage -Recurse | Select-Object FullName, Length
"Package: $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
