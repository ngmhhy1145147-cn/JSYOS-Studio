$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$tmpRoot = Join-Path $repoRoot "_tmp"
$objDir = Join-Path $tmpRoot "peagent"
$appDir = Join-Path $repoRoot "app"
$portableDir = Join-Path $appDir "portable"
$outExe = Join-Path $appDir "JsyOsPeAgent.exe"
$portableExe = Join-Path $portableDir "JsyOsPeAgent.exe"
$srcMain = Join-Path $PSScriptRoot "main.cpp"

New-Item -ItemType Directory -Force -Path $tmpRoot, $objDir, $appDir, $portableDir | Out-Null

$env:TEMP = $tmpRoot
$env:TMP = $tmpRoot

$vcvarsCandidates = @(
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat",
    "C:\Program Files\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
)

$vcvars = $vcvarsCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $vcvars) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($installPath) {
            $cand = Join-Path $installPath "VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path $cand) { $vcvars = $cand }
        }
    }
}

if (-not $vcvars) {
    throw "Could not locate Visual Studio vcvars64.bat (VS 2022/18)."
}

Write-Host "Using vcvars64.bat: $vcvars"
# Link ONLY core Win32 libraries guaranteed present in every WinPE/WinRE.
# Optional DLLs (dwmapi.dll, comdlg32.dll, virtdisk.dll, etc.) are loaded dynamically via LoadLibraryW.
$coreLibs = "kernel32.lib user32.lib gdi32.lib comctl32.lib shell32.lib advapi32.lib ole32.lib"
$cmd = "`"$vcvars`" >nul && set `"TEMP=$tmpRoot`" && set `"TMP=$tmpRoot`" && cl.exe /nologo /utf-8 /std:c++20 /O2 /EHsc /MT /W3 /DUNICODE /D_UNICODE /Fo`"$objDir\\`" /Fd`"$objDir\\`" `"$srcMain`" /link /SUBSYSTEM:CONSOLE /MANIFEST:EMBED /OUT:`"$outExe`" $coreLibs"

& cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outExe)) {
    throw "Compilation of JsyOsPeAgent.exe failed with exit code $LASTEXITCODE"
}

Copy-Item -Path $outExe -Destination $portableExe -Force

if (Test-Path $objDir) {
    Remove-Item -Path $objDir -Recurse -Force -ErrorAction SilentlyContinue
}

$fi = Get-Item $outExe
Write-Host ("Built {0} ({1:N0} bytes) and copied to {2}" -f $outExe, $fi.Length, $portableExe)
