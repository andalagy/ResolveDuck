param (
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    dotnet test tests/ResolveDuck.Core.Tests -c Release -p:RestoreLockedMode=true
    if ($LASTEXITCODE -ne 0) { throw "ResolveDuck engine tests failed." }

    $output = Join-Path $PSScriptRoot "artifacts/$Runtime"
    $publishArgs = @(
        "publish", "src/ResolveDuck.App", "-c", "Release", "-p:ResolveDuckRuntime=$Runtime",
        "-p:RestoreLockedMode=true", "-o", $output
    )
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "ResolveDuck publish failed." }

    $hash = (Get-FileHash -Algorithm SHA256 (Join-Path $output "ResolveDuck.exe")).Hash.ToLowerInvariant()
    Set-Content -Encoding ascii -Path (Join-Path $output "SHA256SUMS.txt") -Value "$hash  ResolveDuck.exe"
    Write-Host "Published $output"
}
finally {
    Pop-Location
}
