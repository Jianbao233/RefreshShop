param(
    [string]$PackageDir = (Join-Path $PSScriptRoot '.publish\package\RefreshShop'),
    [string]$SdkRoot = 'D:\A-Developing\tools\sts2_sdk_by_version',
    [string]$GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2'
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests\package\RefreshShop.PackageTests.csproj'
dotnet build $project -c Release --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Package test build failed' }
$bin = Join-Path $PSScriptRoot 'tests\package\bin\Release\net9.0'
$output = Join-Path ([IO.Path]::GetTempPath()) ('RefreshShopPackageTests-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $output | Out-Null
$cases = @(
    @{ Version='v0.107.1'; Sdk='v0.107.1'; Expected='g0.107.1' },
    @{ Version='v0.111.0'; Sdk='v0.111.0+build24724944'; Expected='g0.111.0' },
    @{ Version='v0.111.0'; Sdk='v0.111.0'; Expected='g0.111.0' },
    @{ Version='v0.113.0'; Sdk='v0.113.0+build26625880'; Expected='g0.113.0' },
    @{ Version='v0.114.0'; Sdk='v0.114.0+build26909018'; Expected='g0.113.0' },
    @{ Version='v0.115.0'; Sdk='v0.115.0+build27301894'; Expected='g0.113.0' },
    @{ Version='v0.111.5'; Sdk='v0.111.0+build24724944'; Expected='g0.111.0' },
    @{ Version='v0.106.0'; Sdk='v0.107.1'; Expected='none' }
)
$results = @()
foreach ($case in $cases) {
    $directory = Join-Path $output ($case.Version + '-' + $case.Sdk)
    New-Item -ItemType Directory -Path $directory | Out-Null
    Get-ChildItem -LiteralPath $bin -File | Copy-Item -Destination $directory
    @{ version=$case.Version } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'release_info.json') -Encoding utf8
    $lines = & (Join-Path $directory 'RefreshShop.PackageTests.exe') $PackageDir (Join-Path $SdkRoot $case.Sdk) (Join-Path $GameDir 'data_sts2_windows_x86_64') $case.Expected 2>&1
    $code = $LASTEXITCODE
    $lines | Set-Content -LiteralPath (Join-Path $directory 'loader.log') -Encoding utf8
    if ($code -ne 0) { $lines | Write-Output; throw "Package loading failed: $directory" }
    $result = $lines | ForEach-Object { $_.ToString() } | Where-Object { $_.StartsWith('{"pass":') } | Select-Object -Last 1 | ConvertFrom-Json
    if (!$result.pass) { throw "No successful package report: $directory" }
    $results += $result
}
$report = [pscustomobject]@{ pass=$true; cases=$results; assertions=($results | Measure-Object assertions -Sum).Sum; files=@(Get-ChildItem -LiteralPath $PackageDir -Recurse -File | ForEach-Object { @{ path=[IO.Path]::GetRelativePath($PackageDir,$_.FullName); sha256=(Get-FileHash -LiteralPath $_.FullName).Hash } }) }
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
$report | ConvertTo-Json -Depth 10
Write-Host "Evidence: $output"
