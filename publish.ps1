<#
.SYNOPSIS
  Produit PersonifyFromPC.exe autonome (un seul fichier, runtime .NET embarqué) dans .\publish\<rid>\

.EXAMPLE
  .\publish.ps1                    # Windows ARM64 (Surface Laptop 7 / Snapdragon X)
  .\publish.ps1 -Runtime win-x64   # PC Intel / AMD
#>
param(
    [ValidateSet('win-arm64', 'win-x64')]
    [string]$Runtime = 'win-arm64',
    [string]$Configuration = 'Release',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root "publish\$Runtime"

if (-not $SkipTests) {
    dotnet test "$root\tests\PersonifyFromPC.Tests" -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Les tests ont échoué." }
}

dotnet publish "$root\src\PersonifyFromPC.App\PersonifyFromPC.csproj" `
    -c $Configuration -r $Runtime -o $out `
    -p:SelfContained=true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=embedded `
    -p:SatelliteResourceLanguages=fr
if ($LASTEXITCODE -ne 0) { throw "La publication a échoué." }

$exe = Join-Path $out 'PersonifyFromPC.exe'
"{0} ({1:N1} Mo)" -f $exe, ((Get-Item $exe).Length / 1MB)
