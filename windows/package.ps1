# Builds dist\release\JARVIS-Setup-<version>.exe: one installer for a clean 64-bit Windows 10/11 PC.
# Run this on 64-bit Windows with the .NET 10 SDK, 64-bit Python 3.12, and internet access.
#
#   powershell -ExecutionPolicy Bypass -File windows\package.ps1
#   powershell -ExecutionPolicy Bypass -File windows\package.ps1 -SkipBrowser     # smaller; browser tools stay unavailable
#
# What ends up in the installer payload:
#   Jarvis.exe                  self-contained C# WinForms cockpit (no .NET install needed on the target)
#   python\                     Python 3.12 embeddable runtime + jarvis_ai + playwright + greenlet + pyee
#   browsers\                   Playwright Chromium for win-x64 (unless -SkipBrowser)
#   Uninstall.exe, docs, notices
#
# The installer script (src\Jarvis.Setup\Setup.cs) is compiled with csc.exe from .NET Framework 4.8,
# which is present on Windows 10/11, so JARVIS-Setup.exe itself needs no runtime.
[CmdletBinding()]
param(
    [string]$BuildPython = "",
    [string]$PythonVersion = "3.12.10",
    [string]$PlaywrightVersion = "1.55.0",
    [switch]$SkipBrowser
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Run windows\package.ps1 on 64-bit Windows. It uses csc.exe from .NET Framework and downloads the Windows Chromium build.' }

$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
$out = Join-Path $dist 'release'
$cache = Join-Path $dist 'cache'
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if (-not $version) { throw 'Could not read Version from Directory.Build.props.' }

# ---------- prerequisites ----------
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { throw 'The .NET 10 SDK is required to publish Jarvis.App.' }

if (-not $BuildPython) {
    $py = Get-Command py -ErrorAction SilentlyContinue
    if ($py) {
        $candidate = & py -3.12 -c "import sys; print(sys.executable)" 2>$null
        if ($LASTEXITCODE -eq 0 -and $candidate) { $BuildPython = ($candidate | Select-Object -First 1).Trim() }
    }
    if (-not $BuildPython) {
        $cmd = Get-Command python -ErrorAction SilentlyContinue
        if ($cmd) { $BuildPython = $cmd.Source }
    }
}
if (-not $BuildPython -or -not (Test-Path $BuildPython)) {
    throw '64-bit Python 3.12 is needed on the build PC (for pip wheels and Playwright Chromium). Install it from python.org, or pass -BuildPython C:\Path\To\python.exe.'
}
$pyver = (& $BuildPython -c "import sys,struct; print('%d.%d-%d' % (sys.version_info[0], sys.version_info[1], struct.calcsize('P')*8))").Trim()
if ($pyver -ne '3.12-64') { throw "The build Python is $pyver. Install 64-bit Python 3.12, or pass -BuildPython with a 3.12 x64 interpreter." }

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage, $out, $cache | Out-Null

# ---------- bundled Python runtime ----------
$embedName = "python-$PythonVersion-embed-amd64.zip"
$embed = Join-Path $cache $embedName
if (-not (Test-Path $embed)) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Write-Host "Downloading $embedName ..."
    Invoke-WebRequest -Uri "https://www.python.org/ftp/python/$PythonVersion/$embedName" -OutFile $embed -UseBasicParsing
}
$pyDir = Join-Path $stage 'python'
Expand-Archive -Path $embed -DestinationPath $pyDir -Force
if (-not (Test-Path (Join-Path $pyDir 'python.exe'))) { throw 'The Python embeddable archive did not contain python.exe.' }

Copy-Item -Recurse (Join-Path $root 'python\jarvis_ai') (Join-Path $pyDir 'jarvis_ai')
Get-ChildItem -Path $pyDir -Recurse -Directory -Filter '__pycache__' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
Copy-Item (Join-Path $root 'python\requirements.txt') (Join-Path $pyDir 'requirements.txt')

# The embedded runtime ignores normal site-packages until its ._pth file lists the folder and enables site.
$sitePackages = Join-Path $pyDir 'Lib\site-packages'
New-Item -ItemType Directory -Force $sitePackages | Out-Null
$pth = Get-ChildItem $pyDir -Filter 'python*._pth' | Select-Object -First 1
if (-not $pth) { throw 'python*._pth was not found in the embedded Python folder.' }
$pthLines = @(Get-Content $pth.FullName)
if ($pthLines -notcontains 'Lib\site-packages') { $pthLines += 'Lib\site-packages' }
if ($pthLines -notcontains 'import site') { $pthLines += 'import site' }
Set-Content -Path $pth.FullName -Value $pthLines -Encoding ASCII

Write-Host "Installing playwright==$PlaywrightVersion into the bundled runtime ..."
& $BuildPython -m pip install --disable-pip-version-check --no-warn-script-location --upgrade --target $sitePackages "playwright==$PlaywrightVersion"
if ($LASTEXITCODE) { throw 'pip install playwright failed. Check the build PC internet connection and pip.' }

# ---------- Playwright Chromium (optional but needed for browser and WhatsApp control) ----------
if (-not $SkipBrowser) {
    $tools = Join-Path $dist 'tools\playwright'
    if (Test-Path $tools) { Remove-Item -Recurse -Force $tools }
    & $BuildPython -m pip install --disable-pip-version-check --no-warn-script-location --upgrade --target $tools "playwright==$PlaywrightVersion"
    if ($LASTEXITCODE) { throw 'pip install playwright (browser downloader) failed.' }
    $browsers = Join-Path $stage 'browsers'
    $oldPy = $env:PYTHONPATH; $oldBrowsers = $env:PLAYWRIGHT_BROWSERS_PATH
    try {
        $env:PYTHONPATH = $tools
        $env:PLAYWRIGHT_BROWSERS_PATH = $browsers
        Write-Host 'Downloading Chromium for Playwright (about 150-250 MB, cached under dist\cache by Playwright)...'
        & $BuildPython -m playwright install chromium
        if ($LASTEXITCODE) { throw 'Playwright could not install Chromium. Re-run normally, or use -SkipBrowser and let the user install Playwright separately.' }
    } finally {
        $env:PYTHONPATH = $oldPy
        $env:PLAYWRIGHT_BROWSERS_PATH = $oldBrowsers
    }
} else {
    Write-Warning '-SkipBrowser: the installer will not include Chromium. Browser actions and WhatsApp will report the not_installed state with setup instructions.'
}

# ---------- C# cockpit (self-contained single file) ----------
Write-Host 'Publishing Jarvis.App (win-x64, self-contained) ...'
& dotnet publish (Join-Path $root 'src\Jarvis.App\Jarvis.App.csproj') -c Release -r win-x64 --self-contained true -v q --nologo `
    -p:DebugType=none -p:DebugSymbols=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -o $stage
if ($LASTEXITCODE -or -not (Test-Path (Join-Path $stage 'Jarvis.exe'))) { throw 'dotnet publish failed for Jarvis.App.' }

# ---------- docs and notices ----------
$docs = Join-Path $stage 'docs'
New-Item -ItemType Directory -Force $docs | Out-Null
foreach ($f in 'README.md', 'NOTICE.md', 'THIRD_PARTY_NOTICES.md') {
    $path = Join-Path $root $f
    if (Test-Path $path) { Copy-Item $path $stage }
}
if (Test-Path (Join-Path $root 'windows\INSTALL.md')) { Copy-Item (Join-Path $root 'windows\INSTALL.md') (Join-Path $docs 'INSTALL.md') }
if (Test-Path (Join-Path $root 'docs')) {
    foreach ($f in 'CONNECTORS.md', 'PLAN.md') {
        $path = Join-Path $root "docs\$f"
        if (Test-Path $path) { Copy-Item $path $docs }
    }
}

# ---------- installer + uninstaller (C# 5, csc.exe from .NET Framework 4.8) ----------
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe was not found at $csc. Build on Windows 10/11 with .NET Framework 4.8 installed." }
$src = Join-Path $root 'src\Jarvis.Setup\Setup.cs'
$manifest = Join-Path $root 'src\Jarvis.Setup\app.manifest'
$refs = @('/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Core.dll')

& $csc /nologo /target:winexe /optimize+ /platform:x64 "/win32manifest:$manifest" @refs "/out:$(Join-Path $stage 'Uninstall.exe')" $src
if ($LASTEXITCODE) { throw 'Building Uninstall.exe failed.' }

$zip = Join-Path $dist 'payload.zip'
if (Test-Path $zip) { Remove-Item -Force $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
Write-Host 'Compressing payload ...'
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

$exe = Join-Path $out "JARVIS-Setup-$version.exe"
& $csc /nologo /target:winexe /optimize+ /platform:x64 "/win32manifest:$manifest" @refs "/resource:$zip,payload.zip" "/out:$exe" $src
if ($LASTEXITCODE) { throw 'Building JARVIS-Setup failed.' }
Remove-Item -Force $zip

$installedMb = ((Get-ChildItem -Recurse $stage -File | Measure-Object Length -Sum).Sum / 1MB)
"{0}  ({1:0} MB installer, {2:0} MB installed)" -f $exe, ((Get-Item $exe).Length / 1MB), $installedMb
if ($SkipBrowser) { Write-Warning 'Built without bundled Chromium (-SkipBrowser).' }
