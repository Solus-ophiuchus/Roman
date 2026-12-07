<#
.SYNOPSIS
  Downloads "Roman Brain" (the offline language model) and puts it next to Roman. Needs the internet once; afterwards Roman is offline again.

.DESCRIPTION
  Roman Brain is the file Qwen3-4B-Instruct-2507-Q4_K_M.gguf (2.4 GB, Apache-2.0 licence, made by Alibaba's Qwen team, quantized by LM Studio).
  It is far too big for a GitHub release or a Windows Installer package, so it is fetched from its public home on Hugging Face:
    https://huggingface.co/lmstudio-community/Qwen3-4B-Instruct-2507-GGUF
  The download is resumable and its SHA-256 checksum is verified before the file is put in place; a file that does not match is deleted.

.PARAMETER InstallDir
  The Roman folder (the one that contains "app" and "models"). Default: the folder the installer recorded in the registry
  (HKCU\Software\Roman\InstallDir), otherwise %LOCALAPPDATA%\Programs\Roman.

.PARAMETER FromFile
  Use a copy of the model you already have (a USB stick, another PC) instead of downloading. It is still checked against the checksum.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Get-RomanBrain.ps1
#>
param(
    [string]$InstallDir,
    [string]$FromFile
)
$ErrorActionPreference = 'Stop'

$name   = 'Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
$url    = "https://huggingface.co/lmstudio-community/Qwen3-4B-Instruct-2507-GGUF/resolve/main/$name"
$sha256 = '8cdb57cbb880d313736a9bc4e3d3d2485f145b5e19cf33783746e753e82641fc'
$size   = 2497280448

if (-not $InstallDir) {
    $InstallDir = (Get-ItemProperty 'HKCU:\Software\Roman' -ErrorAction SilentlyContinue).InstallDir
    if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Roman' }
}
$InstallDir = $InstallDir.TrimEnd('\')
if (-not (Test-Path (Join-Path $InstallDir 'app\Roman.exe'))) {
    throw "Roman is not installed in '$InstallDir' (app\Roman.exe is missing). Install RomanSetup first, or pass -InstallDir."
}
$dir  = Join-Path $InstallDir 'models\llm'
$dest = Join-Path $dir $name
$part = "$dest.part"
New-Item -ItemType Directory -Force -Path $dir | Out-Null

function Test-Hash($file) { (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -eq $sha256 }

if ((Test-Path $dest) -and (Get-Item $dest).Length -eq $size) {
    Write-Host 'Checking the Roman Brain that is already installed...'
    if (Test-Hash $dest) { Write-Host 'Roman Brain is already installed and correct. Nothing to do.'; return }
    Write-Warning 'The installed file does not match the checksum; it will be replaced.'
    Remove-Item -LiteralPath $dest -Force
}

if ($FromFile) {
    if (-not (Test-Path $FromFile)) { throw "File not found: $FromFile" }
    Write-Host "Copying $FromFile ..."
    Copy-Item -LiteralPath $FromFile -Destination $part -Force
}
else {
    $free = (Get-PSDrive -Name ([IO.Path]::GetPathRoot($dir).Substring(0, 1))).Free
    if ($free -lt ($size + 300MB)) { throw ('Not enough free disk space: Roman Brain needs about 2.7 GB and only {0:N1} GB is free.' -f ($free / 1GB)) }
    Write-Host 'Downloading Roman Brain (2.4 GB) from Hugging Face. This can take a while; you can stop it (Ctrl+C) and run this again to resume.'
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (-not (Test-Path $curl)) { throw 'curl.exe was not found (it comes with Windows 10 and 11).' }
    & $curl --location --fail --continue-at - --retry 5 --retry-delay 3 --progress-bar --output $part $url
    if ($LASTEXITCODE -ne 0) { throw "The download failed (curl exit code $LASTEXITCODE). Run this script again to resume." }
}

Write-Host 'Checking the file (SHA-256)...'
if ((Get-Item $part).Length -ne $size -or -not (Test-Hash $part)) {
    Remove-Item -LiteralPath $part -Force
    throw 'The file does not match the expected checksum, so it was deleted and NOT installed. Try again, or use -FromFile with a good copy.'
}
Move-Item -LiteralPath $part -Destination $dest -Force
Write-Host "Roman Brain installed: $dest"
Write-Host 'Roman uses it automatically from now on (restart Roman from the tray menu if it is running: right-click the icon > Exit, then start it again).'
