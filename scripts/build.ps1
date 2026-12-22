# -Channel nightly adds the opt-in cloud sign-in/API backends; stable (default) stays local-only.
param([ValidateSet('stable', 'nightly')][string]$Channel = 'stable')
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$dotnet = '.tools/dotnet10/dotnet.exe', '.tools/dotnet/dotnet.exe' | ForEach-Object { Join-Path $taskRoot $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1 # .tools/dotnet10: see setup.ps1
if (!$dotnet) { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }
& $dotnet publish (Join-Path $taskRoot 'src/Tsuzuki/Tsuzuki.csproj') -c Release -r win-x64 --self-contained true "-p:Channel=$Channel" -p:Qa=false -o (Join-Path $taskRoot 'artifacts/app') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host 'Ready: double-click Start Translator.cmd in the project folder.'
