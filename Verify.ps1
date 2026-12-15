param([string]$GameDir = (Join-Path $PSScriptRoot '../..'))
$ErrorActionPreference = 'Stop'
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
foreach ($project in 'AdaptiveLLMContext.csproj','tests/AdaptiveContextChecks.csproj','tests/MonoHost/MonoHost.csproj') {
    dotnet build (Join-Path $PSScriptRoot $project) -c Release --nologo "-p:GameDir=$GameDir" -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw "Build failed for $project" }
}
$hostDll = Join-Path $PSScriptRoot 'tests/MonoHost/bin/Release/net9.0/MonoHost.dll'
$checks = Join-Path $PSScriptRoot 'tests/bin/Release/net48/AdaptiveContextChecks.exe'
dotnet $hostDll $GameDir $checks
if ($LASTEXITCODE) { throw "Adaptive context checks failed with exit code $LASTEXITCODE" }
