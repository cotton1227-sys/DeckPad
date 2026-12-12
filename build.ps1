param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Output = "dist",
    [switch]$SelfContained,
    [switch]$Clean,
    [switch]$BuildOnly,
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if ($Clean) {
    Write-Host "[DeckPad] Cleaning bin, obj, $Output ..." -ForegroundColor Cyan
    foreach ($dir in @("bin", "obj", $Output)) {
        if (Test-Path $dir) {
            Remove-Item -Recurse -Force $dir
        }
    }
}

$extraArgs = @()
if ($NoRestore) {
    $extraArgs += "--no-restore"
}

if ($BuildOnly) {
    Write-Host "[DeckPad] Building ($Configuration)..." -ForegroundColor Cyan
    dotnet build DeckPad.csproj -c $Configuration @extraArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "[DeckPad] Build succeeded." -ForegroundColor Green
    exit 0
}

$outPath = Join-Path $PSScriptRoot $Output
$selfContainedArg = if ($SelfContained) { "true" } else { "false" }

Write-Host "[DeckPad] Publishing ($Configuration, $Runtime, SelfContained=$selfContainedArg) -> $outPath" -ForegroundColor Cyan

dotnet publish DeckPad.csproj `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContainedArg `
    -p:PublishSingleFile=true `
    -o $outPath `
    @extraArgs

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item -Path (Join-Path $PSScriptRoot "index.html") -Destination $outPath -Force
$outConfig = Join-Path $outPath "config.json"
if (-not (Test-Path $outConfig)) {
    Copy-Item -Path (Join-Path $PSScriptRoot "config.json") -Destination $outConfig
}

Write-Host "[DeckPad] Done! Output: $outPath" -ForegroundColor Green
