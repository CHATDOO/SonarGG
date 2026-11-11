# run_tests.ps1 - builds SonarGG (Release) and runs tests\SonarGG.Tests.
# Never installs the APO, never writes HKLM, never restarts audio services:
# install.ps1 / uninstall.ps1 are only executed with -DryRun.
#   powershell -ExecutionPolicy Bypass -File tests\run_tests.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& dotnet build (Join-Path $root 'SonarGG.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'build SonarGG echoue' }
& dotnet run -c Release --project (Join-Path $PSScriptRoot 'SonarGG.Tests\SonarGG.Tests.csproj')
exit $LASTEXITCODE
