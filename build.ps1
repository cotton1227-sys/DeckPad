param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Output = "",
    [switch]$SelfContained,
    [switch]$Clean,
    [switch]$BuildOnly,
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if ($Clean) {
    Write-Host "[DeckPad] Cleaning bin, obj ..." -ForegroundColor Cyan
    foreach ($dir in @("bin", "obj")) {
        if (Test-Path $dir) {
            Remove-Item -Recurse -Force $dir
        }
    }
    if ($Output -and (Test-Path $Output)) {
        Remove-Item -Recurse -Force $Output
    }
}

$extraArgs = @()
if ($NoRestore) {
    $extraArgs += "--no-restore"
}

Write-Host "[DeckPad] Building ($Configuration)..." -ForegroundColor Cyan
dotnet build DeckPad.csproj -c $Configuration @extraArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($BuildOnly) {
    Write-Host "[DeckPad] Build succeeded." -ForegroundColor Green
    exit 0
}

$selfContainedArg = if ($SelfContained) { "true" } else { "false" }
$publishArgs = @(
    "publish", "DeckPad.csproj",
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained", $selfContainedArg,
    "-p:PublishSingleFile=true"
)
if ($Output) {
    $publishArgs += @("-o", $Output)
}
$publishArgs += $extraArgs

$outPath = if ($Output) {
    Join-Path $PSScriptRoot $Output
} else {
    Join-Path $PSScriptRoot "bin\$Configuration\net8.0-windows10.0.19041.0\$Runtime\publish"
}

Write-Host "[DeckPad] Publishing ($Configuration, $Runtime, SelfContained=$selfContainedArg) -> $outPath" -ForegroundColor Cyan
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (Test-Path $outPath) {
    Copy-Item -Path (Join-Path $PSScriptRoot "index.html") -Destination $outPath -Force
    $outConfig = Join-Path $outPath "config.json"
    if (-not (Test-Path $outConfig)) {
        Copy-Item -Path (Join-Path $PSScriptRoot "config.json") -Destination $outConfig
    }
}

Write-Host "[DeckPad] Done! Output: $outPath" -ForegroundColor Green
