param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $root "dist"

if (Test-Path $distDir) {
    Remove-Item $distDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }

Write-Host "Publishing NiteMetrics (win-x64, SingleFile, SelfContained=$selfContained)..." -ForegroundColor Cyan
dotnet publish (Join-Path $root "src\NiteMetrics.App\NiteMetrics.App.csproj") `
    -c Release `
    -r win-x64 `
    -p:Platform=x64 `
    --self-contained $selfContained `
    -p:PublishSingleFile=true `
    -p:PublishReadyToRun=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $distDir

Get-ChildItem $distDir | Select-Object Name, @{N="SizeMB";E={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
