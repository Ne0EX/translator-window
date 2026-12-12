param([string]$Python = 'py', [switch]$Cuda)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
# Test for the pinned SDK itself: an older .tools/dotnet (8.x) cannot build the net10.0 target.
if (!(Test-Path -LiteralPath (Join-Path $taskRoot '.tools/dotnet/sdk/10.0.405'))) {
    New-Item -ItemType Directory -Force (Join-Path $taskRoot '.tools') | Out-Null
    $installer = Join-Path $taskRoot '.tools/dotnet-install.ps1'
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installer -UseBasicParsing
    & $installer -Version '10.0.405' -InstallDir (Join-Path $taskRoot '.tools/dotnet') -NoPath
    if ($LASTEXITCODE -ne 0) { throw 'Workspace .NET SDK installation failed.' }
}
& (Join-Path $taskRoot 'local-model/setup.ps1') -Python $Python -Cuda:$Cuda
& (Join-Path $PSScriptRoot 'setup-ocr.ps1')
& (Join-Path $taskRoot 'local-ocr/setup.ps1') -Cuda:$Cuda
& (Join-Path $PSScriptRoot 'build.ps1')
