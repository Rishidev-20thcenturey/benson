param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Push-Location $Root
try {
    if (-not $SkipTests) {
        Write-Host "Running Benson.Tests..." -ForegroundColor Cyan
        dotnet test src/Benson.Tests/Benson.Tests.csproj -c $Configuration --nologo
    }

    $OutDir = Join-Path $Root "dist/Benson-$Runtime"
    if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }

    $SelfContained = if ($FrameworkDependent) { "false" } else { "true" }
    Write-Host "Publishing Benson ($Configuration, $Runtime, SelfContained=$SelfContained)..." -ForegroundColor Cyan
    dotnet publish src/Benson.Windows/Benson.Windows.csproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained $SelfContained `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $OutDir `
        --nologo

    Write-Host "Built: $OutDir\Benson.exe" -ForegroundColor Green
    Get-Item (Join-Path $OutDir "Benson.exe") | Select-Object Name, @{N="MB";E={[math]::Round($_.Length/1MB,2)}}
}
finally {
    Pop-Location
}
