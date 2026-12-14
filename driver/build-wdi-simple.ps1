# Rebuilds driver\wdi-simple.exe from libwdi source (https://github.com/pbatard/libwdi).
#
# WheelBridge runs it to bind the wheel to WinUSB: the same thing Zadig does,
# but for this one device and without a UI. libwdi-winusb-inbox.patch makes it
# use the WinUSB driver that ships with Windows 10+, so the old WDK 8
# coinstallers its stock build expects aren't needed.
#
# Needs git and Visual Studio 2022 (or its Build Tools) with the C++ x64/x86
# tools. Run from anywhere:  powershell -File driver\build-wdi-simple.ps1

$ErrorActionPreference = 'Stop'

$Commit = '30df0c0e051b0132c4b9ebed8c054bc8eb3aaaec'  # libwdi master, 2025-07-17
$DriverDir = $PSScriptRoot
$WorkDir = Join-Path $env:TEMP 'wheelbridge-libwdi'

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'MSBuild not found: install Visual Studio 2022 Build Tools with the C++ workload.' }

if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
git clone --quiet https://github.com/pbatard/libwdi.git $WorkDir
if ($LASTEXITCODE) { throw 'git clone failed' }
git -C $WorkDir checkout --quiet $Commit
if ($LASTEXITCODE) { throw 'git checkout failed' }
git -C $WorkDir apply --whitespace=nowarn (Join-Path $DriverDir 'libwdi-winusb-inbox.patch')
if ($LASTEXITCODE) { throw 'git apply failed' }

# libwdi's build runs a freshly built tool (embedder.exe) from its own folder,
# which this setting would block.
$env:NoDefaultCurrentDirectoryInExePath = $null
& $msbuild (Join-Path $WorkDir 'libwdi.sln') '-t:examples\wdi-simple' -p:Configuration=Release -p:Platform=x64 -m -v:m -nologo
if ($LASTEXITCODE) { throw 'build failed' }

Copy-Item (Join-Path $WorkDir 'x64\Release\examples\wdi-simple.exe') $DriverDir -Force
Copy-Item (Join-Path $WorkDir 'COPYING-LGPL') (Join-Path $DriverDir 'libwdi-COPYING-LGPL.txt') -Force
Copy-Item (Join-Path $WorkDir 'COPYING') (Join-Path $DriverDir 'libwdi-COPYING-GPL.txt') -Force
Write-Host "Built $DriverDir\wdi-simple.exe"
