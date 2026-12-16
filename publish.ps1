<#
.SYNOPSIS
  Produit un EXE Windows autonome dans publish\<rid>\, ou léger dans publish\<rid>-light\.
.EXAMPLE
  .\publish.ps1
.EXAMPLE
  .\publish.ps1 -Runtime win-x64 -FrameworkDependent
#>
param(
    [ValidateSet('win-arm64', 'win-x64')]
    [string]$Runtime = 'win-arm64',
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$variant = if ($FrameworkDependent) { "$Runtime-light" } else { $Runtime }
$out = Join-Path $root "publish\$variant"

if (-not $SkipTests) {
    dotnet test "$root\tests\PersonifyFromPC.Tests" -c $Configuration --artifacts-path "$root\artifacts\tests"
    if ($LASTEXITCODE -ne 0) { throw 'Les tests ont échoué.' }
}

$modeProperties = if ($FrameworkDependent) {
    '-p:SelfContained=false', '-p:EnableCompressionInSingleFile=false'
} else {
    '-p:SelfContained=true', '-p:EnableCompressionInSingleFile=true'
}

# Séparer aussi les intermédiaires : à RID égal, les deux modes utilisent des hôtes différents.
dotnet publish "$root\src\PersonifyFromPC.App\PersonifyFromPC.csproj" `
    -c $Configuration -r $Runtime -o $out `
    --artifacts-path "$root\artifacts\build\$variant" `
    @modeProperties `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=embedded `
    -p:SatelliteResourceLanguages=fr
if ($LASTEXITCODE -ne 0) { throw "Échec de la publication de $variant." }

$entries = @(Get-ChildItem -LiteralPath $out -Force)
if ($entries.Count -ne 1 -or $entries[0] -isnot [System.IO.FileInfo] -or
    $entries[0].Name -cne 'PersonifyFromPC.exe' -or $entries[0].Length -eq 0) {
    throw "Sortie non monofichier dans $out. Vérifier les dépendances et les fichiers résiduels ; ne pas distribuer l'EXE seul."
}
"{0} ({1:N1} Mo)" -f $entries[0].FullName, ($entries[0].Length / 1MB)
