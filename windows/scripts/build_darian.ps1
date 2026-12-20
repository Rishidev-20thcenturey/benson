<#
.SYNOPSIS
    Optionally clones AustinAWay/Darian-Voice (MIT) at a pinned 40-char commit SHA
    and compiles darian-{pico,nano,clear}.exe into resources/Darian/ so Benson bundles
    the native zero-idle-RAM local voice helpers.
    When these helpers are absent, Benson automatically falls back to Windows OneCore / SAPI TTS.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$CommitSha,

    [string]$RepoUrl = "https://github.com/AustinAWay/Darian-Voice.git",
    [string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "resources/Darian")
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$ExpectedTiers = @("pico", "nano", "clear")
$WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ("darian-build-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

try {
    Write-Host "Fetching $RepoUrl at pinned commit $CommitSha..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
    git -C $WorkDir init -q
    git -C $WorkDir remote add origin $RepoUrl
    git -C $WorkDir fetch --depth 1 origin $CommitSha
    git -C $WorkDir checkout --detach FETCH_HEAD

    $ActualSha = (git -C $WorkDir rev-parse HEAD).Trim().ToLowerInvariant()
    if ($ActualSha -ne $CommitSha.ToLowerInvariant()) {
        throw "Commit SHA mismatch: expected $CommitSha, got $ActualSha"
    }

    Push-Location $WorkDir
    try {
        if (Test-Path "CMakeLists.txt") {
            cmake -B build -DCMAKE_BUILD_TYPE=Release
            cmake --build build --config Release --parallel
            foreach ($Tier in $ExpectedTiers) {
                $Bin = Get-ChildItem -Path build -Recurse -File -Filter "darian-$Tier.exe" | Select-Object -First 1
                if ($Bin) {
                    Copy-Item $Bin.FullName -Destination (Join-Path $OutDir "darian-$Tier.exe") -Force
                }
            }
        }
        else {
            $Compiler = Get-Command clang++, g++, cl -ErrorAction SilentlyContinue | Select-Object -First 1
            if (-not $Compiler) {
                throw "No C++17 compiler (cl, clang++, or g++) or CMakeLists.txt found."
            }
            Write-Host "Using compiler: $($Compiler.Name)" -ForegroundColor Cyan
            foreach ($Tier in $ExpectedTiers) {
                $Src = Get-ChildItem -Recurse -File -Filter "*$Tier*.cpp" | Select-Object -First 1
                if ($Src) {
                    $Exe = Join-Path $OutDir "darian-$Tier.exe"
                    if ($Compiler.Name -eq "cl.exe") {
                        & cl /std:c++17 /O2 /EHsc $Src.FullName "/Fe:$Exe"
                    }
                    else {
                        & $Compiler.Source -std=c++17 -O3 $Src.FullName -o $Exe
                    }
                }
            }
        }
    }
    finally {
        Pop-Location
    }

    $Built = @()
    foreach ($Tier in $ExpectedTiers) {
        $Path = Join-Path $OutDir "darian-$Tier.exe"
        if (Test-Path $Path) {
            $Hash = (Get-FileHash -Algorithm SHA256 $Path).Hash.ToLowerInvariant()
            $Built += [PSCustomObject]@{ Name = "darian-$Tier.exe"; Bytes = (Get-Item $Path).Length; SHA256 = $Hash }
        }
    }
    if ($Built.Count -eq 0) {
        throw "No darian-{pico,nano,clear}.exe binaries were produced."
    }
    Write-Host "Compiled Darian helpers:" -ForegroundColor Green
    $Built | Format-Table -AutoSize
}
finally {
    if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir -ErrorAction SilentlyContinue }
}
