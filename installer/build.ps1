# Builds dist\Roman-<version>\   (needs: .NET 8 SDK, WiX 5 with the UI + Util extensions)
#   RomanSetup-<version>.msi            the program + Whisper speech model + language-model engine. Works on its own.
#   Brain\<model>.gguf                  the offline language model (2.4 GB). Too big for an MSI (Windows Installer cannot
#                                       hold a file of 2 GiB or more), so it is copied in by a script instead.
#   Install Roman.cmd                   installs Roman, then copies in the Brain
#   Install Roman Brain.cmd             only the Brain (for someone who already has Roman)
# Steps:
#   1. self-contained publish of the app (own .NET runtime inside, only 64-bit Windows natives)
#   2. adds the Visual C++ runtime DLLs the native engines need (clean PCs may not have them)
#   3. packages app + Whisper model + readme into the MSI
#   4. writes the Brain folder and the install scripts
# Run from anywhere:  powershell -File installer\build.ps1
param(
    [string]$Version = '2.3.1',
    [string]$ModelDir = (Join-Path $env:USERPROFILE 'Roman\models'),                   # folder containing ggml-small.en.bin (see docs\BUILDING.md)
    [string]$BrainFile = (Join-Path $env:USERPROFILE 'Roman\models\llm\Qwen3-4B-Instruct-2507-Q4_K_M.gguf'),
    [switch]$SkipBrain
)
$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent $PSScriptRoot
$inst    = $PSScriptRoot
$stage   = Join-Path $inst 'staging'
$out     = Join-Path $root "dist\Roman-$Version"
$wix     = Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'
$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')

if (-not (Test-Path (Join-Path $ModelDir 'ggml-small.en.bin'))) { throw "Whisper model not found in $ModelDir" }
if (-not $SkipBrain -and -not (Test-Path $BrainFile)) { throw "Language model not found: $BrainFile (use -SkipBrain to build without it)" }

# 1. publish
if (Test-Path $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
dotnet publish (Join-Path $root 'Roman.csproj') -c Release -r win-x64 --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=en -p:Version=$Version -o (Join-Path $stage 'app')
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
Remove-Item -LiteralPath (Join-Path $stage 'app\runtimes\win-arm64'), (Join-Path $stage 'app\runtimes\win-x86') -Recurse -Force -ErrorAction SilentlyContinue

# 2. app-local Visual C++ runtime. Windows resolves a native library's dependencies from the library's OWN folder
#    first, so the copies sit next to every native engine (Whisper in runtimes\win-x64 and runtimes\vulkan\win-x64, the
#    language model in runtimes\win-x64\native\<cpu type | vulkan>); also kept beside the exe.
$nativeDirs = @('app') +
    @(Get-ChildItem (Join-Path $stage 'app\runtimes') -Recurse -Filter '*.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^(whisper|llama|ggml.*)\.dll$' } |
        ForEach-Object { $_.DirectoryName.Substring($stage.Length + 1) } | Sort-Object -Unique)   # every folder that holds a native engine (CPU and graphics-card builds)
foreach ($n in 'msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','vcomp140.dll') {
    foreach ($sub in $nativeDirs) {
        Copy-Item -LiteralPath (Join-Path $env:WINDIR "System32\$n") -Destination (Join-Path $stage "$sub\$n") -Force
    }
}

# 3. MSI
if (Test-Path $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null
$msi = Join-Path $out "RomanSetup-$Version.msi"
Push-Location $inst
try {
    & $wix build Package.wxs -arch x64 -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext `
        -d "StagingDir=$stage" -d "ModelDir=$ModelDir" -d "AppVersion=$Version" -o $msi
    if ($LASTEXITCODE -ne 0) { throw 'wix build failed' }
    # Windows Installer consistency checks. ICE38/64/91 are the usual advisory notes for per-user installs
    # (they want a registry key per file for roaming profiles); everything else must pass.
    & $wix msi validate $msi -sice ICE38 -sice ICE64 -sice ICE91
    if ($LASTEXITCODE -ne 0) { throw 'msi validation failed' }
} finally { Pop-Location }
Remove-Item (Join-Path $out '*.wixpdb') -Force -ErrorAction SilentlyContinue   # debug symbols of the installer, not needed

# 4. the Brain and the scripts that install things
if (-not $SkipBrain) {
    $brainDir = Join-Path $out 'Brain'
    New-Item -ItemType Directory -Force -Path $brainDir | Out-Null
    $gguf = Split-Path -Leaf $BrainFile
    # a hard link (same disk, no extra space, instant); an ordinary copy when that isn't possible
    try { New-Item -ItemType HardLink -Path (Join-Path $brainDir $gguf) -Target $BrainFile -ErrorAction Stop | Out-Null }
    catch { Copy-Item -LiteralPath $BrainFile -Destination $brainDir -Force }

    # copies the model next to Roman: the folder the Roman installer recorded, otherwise the default one
    @"
@echo off
rem Copies the Roman Brain (the offline language model) next to Roman. Keep the Brain folder next to this file.
setlocal
set "RDIR=%LOCALAPPDATA%\Programs\Roman\"
for /f "tokens=2,*" %%A in ('reg query "HKCU\Software\Roman" /v InstallDir 2^>nul ^| findstr /i InstallDir') do set "RDIR=%%B"
if not exist "%~dp0Brain\$gguf" (
  echo The Brain folder is missing next to this file, so there is nothing to install.
  goto :end
)
echo Copying the Roman Brain (2.4 GB) to "%RDIR%models\llm" - this takes a minute...
robocopy "%~dp0Brain" "%RDIR%models\llm" *.gguf /NJH /NJS /NDL /NFL /NP /R:1 /W:1 >nul
if errorlevel 8 (
  echo The copy failed - is there enough free disk space?
) else (
  echo Roman Brain installed. Roman uses it automatically from now on.
)
:end
if /i not "%~1"=="/quiet" pause
"@ | Set-Content -Encoding ascii (Join-Path $out 'Install Roman Brain.cmd')

    @"
@echo off
rem Installs Roman, then the Roman Brain. Keep this file, the .msi and the Brain folder together.
echo Installing Roman...
start /wait "" msiexec /i "%~dp0RomanSetup-$Version.msi"
if errorlevel 1 (
  echo Roman was not installed, so the Brain was not installed either.
  pause
  goto :eof
)
call "%~dp0Install Roman Brain.cmd" /quiet
echo.
echo All done. Say "Hey Roman" to try it.
pause
"@ | Set-Content -Encoding ascii (Join-Path $out 'Install Roman.cmd')
}
Copy-Item (Join-Path $inst 'README.txt') (Join-Path $out 'README.txt') -Force
Copy-Item (Join-Path $inst 'Get-RomanBrain.ps1') (Join-Path $out 'Get-RomanBrain.ps1') -Force        # downloads Roman Brain (for people who got only the .msi)
Copy-Item (Join-Path $inst 'Get Roman Brain.cmd') (Join-Path $out 'Get Roman Brain.cmd') -Force

# checksums, so a copy that travelled by USB stick or cloud drive can be checked:  Get-FileHash <file> -Algorithm SHA256
Get-ChildItem $out -Recurse -File -Include *.msi, *.gguf | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($out.Length + 1)
} | Set-Content -Encoding ascii (Join-Path $out 'SHA256SUMS.txt')

Get-ChildItem $out -Recurse -File | ForEach-Object { "{0,10:N1} MB  {1}" -f ($_.Length / 1MB), $_.FullName.Substring($out.Length + 1) }
