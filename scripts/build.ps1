# -Channel nightly adds the opt-in cloud sign-in/API backends; stable (default) stays local-only.
param([ValidateSet('stable', 'nightly')][string]$Channel = 'stable')
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $taskRoot '.tools/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }
& $dotnet publish (Join-Path $taskRoot 'src/Translumo/Translumo.csproj') -c Release -r win-x64 --self-contained true "-p:Channel=$Channel" -o (Join-Path $taskRoot 'artifacts/app') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host 'Ready: double-click Start Translator.cmd in the project folder.'
