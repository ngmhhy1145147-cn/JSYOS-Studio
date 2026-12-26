param(
    [switch]$CleanIntermediates,
    [switch]$SkipRestore
)

$ErrorActionPreference = "Stop"

$repoRoot = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$dotnetHome = Join-Path $repoRoot "_dotnet_home"
$nugetPkgs = Join-Path $repoRoot "_nuget"
$tmpDir = Join-Path $repoRoot "_tmp"
$appDir = Join-Path $repoRoot "app"
$portableDir = Join-Path $appDir "portable"
$slnPath = Join-Path $repoRoot "JsyOsStudio.sln"
$appProj = Join-Path $repoRoot "src\JsyOs.App\JsyOs.App.csproj"
$peAgentBuild = Join-Path $repoRoot "src\JsyOs.PeAgent\build.ps1"

foreach ($cacheDir in @($dotnetHome, $nugetPkgs, $tmpDir)) {
    $fullCache = [System.IO.Path]::GetFullPath($cacheDir)
    if (-not $fullCache.StartsWith($repoRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to create intermediate directory outside repo root: $fullCache"
    }
}

New-Item -ItemType Directory -Force -Path $dotnetHome, $nugetPkgs, $tmpDir, $appDir, $portableDir | Out-Null

$env:DOTNET_CLI_HOME = $dotnetHome
$env:NUGET_PACKAGES = $nugetPkgs
$env:TEMP = $tmpDir
$env:TMP = $tmpDir

Write-Host "[1/5] Building native zero-dependency JsyOsPeAgent.exe..."
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $peAgentBuild
if ($LASTEXITCODE -ne 0) {
    throw "JsyOsPeAgent.exe build failed with exit code $LASTEXITCODE"
}

$builtAgent = Join-Path $appDir "JsyOsPeAgent.exe"
$stagedAgent = Join-Path $tmpDir "JsyOsPeAgent.exe"
if (-not (Test-Path $builtAgent)) {
    throw "Expected JsyOsPeAgent.exe not found at $builtAgent"
}
Copy-Item -Path $builtAgent -Destination $stagedAgent -Force

if (-not $SkipRestore) {
    Write-Host "[2/5] Restoring NuGet packages off-C: ($nugetPkgs)..."
    & dotnet restore $slnPath --packages $nugetPkgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed with exit code $LASTEXITCODE"
    }
}
else {
    Write-Host "[2/5] Skipping restore (-SkipRestore)."
}

Write-Host "[3/5] Publishing lightweight build -> $appDir"
& dotnet publish $appProj -c Release -r win-x64 --no-self-contained -o $appDir
if ($LASTEXITCODE -ne 0) {
    throw "Lightweight dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "[4/5] Publishing self-contained portable build -> $portableDir"
& dotnet publish $appProj -c Release -r win-x64 --self-contained true -o $portableDir
if ($LASTEXITCODE -ne 0) {
    throw "Portable dotnet publish failed with exit code $LASTEXITCODE"
}

Copy-Item -Path $stagedAgent -Destination (Join-Path $appDir "JsyOsPeAgent.exe") -Force
Copy-Item -Path $stagedAgent -Destination (Join-Path $portableDir "JsyOsPeAgent.exe") -Force

$lightExe = Join-Path $appDir "JsyOsStudio.exe"
$portableExe = Join-Path $portableDir "JsyOsStudio.exe"
$lightAgent = Join-Path $appDir "JsyOsPeAgent.exe"
$portableAgent = Join-Path $portableDir "JsyOsPeAgent.exe"

foreach ($required in @($lightExe, $portableExe, $lightAgent, $portableAgent)) {
    if (-not (Test-Path $required)) {
        throw "Packaging verification failed: missing $required"
    }
}

Write-Host "[5/5] Packaging verified:"
foreach ($item in @($lightExe, $lightAgent, $portableExe, $portableAgent)) {
    $fi = Get-Item $item
    Write-Host ("  - {0} ({1:N0} bytes)" -f $fi.FullName, $fi.Length)
}

if ($CleanIntermediates) {
    Write-Host "Cleaning all bin\, obj\, and _* intermediate directories under $repoRoot (excluding .git)..."
    try {
        & dotnet build-server shutdown | Out-Null
    }
    catch {
        # Best-effort shutdown so MSBuild/Razor servers release handles in _tmp / _dotnet_home
    }

    $targets = Get-ChildItem -Path $repoRoot -Recurse -Directory -Force |
        Where-Object {
            $_.FullName -notmatch '\\\.git(\\|$)' -and
            ($_.Name -in @("bin", "obj") -or $_.Name -like "_*")
        } |
        Sort-Object { $_.FullName.Length } -Descending

    foreach ($dir in $targets) {
        if (Test-Path $dir.FullName) {
            Remove-Item -Path $dir.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    foreach ($cacheDir in @($dotnetHome, $nugetPkgs, $tmpDir)) {
        $fullCache = [System.IO.Path]::GetFullPath($cacheDir)
        if ($fullCache.StartsWith($repoRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path $fullCache)) {
            Remove-Item -Path $fullCache -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $retainedFiles = Get-ChildItem -Path $repoRoot -Recurse -File -Force |
        Where-Object { $_.FullName -notmatch '\\\.git(\\|$)' }
    $totalBytes = ($retainedFiles | Measure-Object -Property Length -Sum).Sum
    if ($null -eq $totalBytes) { $totalBytes = 0 }
    Write-Host ("Cleanup complete. Retained non-.git files: {0:N0}, Total size: {1:N0} bytes ({2:F2} MB)" -f $retainedFiles.Count, $totalBytes, ($totalBytes / 1MB))
}
