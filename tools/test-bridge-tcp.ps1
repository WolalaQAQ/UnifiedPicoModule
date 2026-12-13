param([string]$ArtifactsPath)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($ArtifactsPath)) { $ArtifactsPath = Join-Path $root ('artifacts/bridge-tcp/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')) }
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
New-Item -ItemType Directory -Path $ArtifactsPath -Force | Out-Null
& dotnet build (Join-Path $PSScriptRoot 'BridgeTcpTests/BridgeTcpTests.csproj') -c Release --artifacts-path $ArtifactsPath --nologo
if ($LASTEXITCODE -ne 0) { throw 'Bridge TCP tests build failed; prepare the pinned SDK with tools/build.ps1 first.' }
$dll = Join-Path $ArtifactsPath 'bin/BridgeTcpTests/release/BridgeTcpTests.dll'
& dotnet $dll (Join-Path $ArtifactsPath 'results.json')
if ($LASTEXITCODE -ne 0) { throw 'Bridge TCP tests failed.' }
Write-Host "Bridge TCP test results: $ArtifactsPath"
Write-Host 'Only ephemeral loopback ports were used; no headset, host installation or user configuration changes.'
