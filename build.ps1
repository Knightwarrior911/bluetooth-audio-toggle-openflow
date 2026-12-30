$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw 'Install .NET Framework build tools.' }
$out = Join-Path $root 'build'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$core = Join-Path $root 'switcher\RayBanAudioCore.cs'
$cli = Join-Path $root 'switcher\RayBanToggle.cs'
$hotkey = Join-Path $root 'switcher\RayBanHotkey.cs'
& $csc /nologo /target:exe "/out:$out\RayBanToggle.exe" /r:System.Windows.Forms.dll $core $cli
if ($LASTEXITCODE -ne 0) { throw 'CLI build failed' }
& $csc /nologo /target:winexe "/out:$out\RayBanHotkey.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll $core $hotkey
if ($LASTEXITCODE -ne 0) { throw 'Hotkey build failed' }
