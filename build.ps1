param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$GameDir = $env:STS2_GAME_DIR,
    [string]$SdkRoot = 'D:\A-Developing\tools\sts2_sdk_by_version',
    [switch]$Stage,
    [switch]$Deploy,
    [switch]$Archive
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$manifestPath = Join-Path $root 'mod_manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$targets = @('g0.107.1', 'g0.111.0', 'g0.113.0')
if ($manifest.min_game_version -ne '0.107.1') { throw 'Minimum supported game version must be 0.107.1.' }
$numericVersion = $manifest.version.Split('-')[0] + '.0'
function Assert-Version([string]$path) {
    if ([Reflection.AssemblyName]::GetAssemblyName($path).Version.ToString() -ne $numericVersion) { throw "DLL / manifest version mismatch: $path" }
}
function Assert-Package([string]$path, [switch]$CheckVersion) {
    $expected = @('RefreshShop.dll', 'mod_manifest.json') + @($targets | ForEach-Object { "bin\$_\RefreshShop.Impl.dll" })
    $actual = @(Get-ChildItem -LiteralPath $path -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($path, $_.FullName) })
    if (@(Compare-Object $expected $actual).Count -ne 0) { throw "Unexpected package contents: $path" }
    if ($CheckVersion) {
        Assert-Version (Join-Path $path 'RefreshShop.dll')
        foreach ($target in $targets) { Assert-Version (Join-Path $path "bin\$target\RefreshShop.Impl.dll") }
    }
}
dotnet build (Join-Path $root 'RefreshShop.csproj') -c $Configuration --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Implementation build failed' }
$dll = Join-Path $root ".godot\mono\temp\bin\$Configuration\RefreshShop.Impl.dll"
Assert-Version $dll
# Game APIs are accessed by reflection; one tested implementation supports all three SDKs.
$loaderSdk = Join-Path $SdkRoot 'v0.107.1'
dotnet build (Join-Path $root 'loader\RefreshShop.Loader.csproj') -c $Configuration "-p:GameDataDir=$loaderSdk" --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Version loader build failed' }
$loader = Join-Path $root "loader\bin\$Configuration\net9.0\RefreshShop.dll"
Assert-Version $loader
$package = Join-Path $root '.publish\package\RefreshShop'
if (Test-Path -LiteralPath $package) { Assert-Package $package }
New-Item -ItemType Directory -Path $package -Force | Out-Null
Copy-Item -LiteralPath $loader -Destination (Join-Path $package 'RefreshShop.dll') -Force
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $package 'mod_manifest.json') -Force
foreach ($target in $targets) {
    $directory = Join-Path $package "bin\$target"
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    Copy-Item -LiteralPath $dll -Destination (Join-Path $directory 'RefreshShop.Impl.dll') -Force
}
Assert-Package $package -CheckVersion
if ($Stage -or $Deploy -or $Archive) {
    $stageRoot = Join-Path $root 'torelease'
    $staging = Join-Path $stageRoot 'RefreshShop'
    if (Test-Path -LiteralPath $stageRoot) {
        $extra = @(Get-ChildItem -LiteralPath $stageRoot -Force | Where-Object Name -notin @('RefreshShop','RefreshShop.dll','mod_manifest.json'))
        if ($extra.Count) { throw 'Unexpected files in staging; review before packaging.' }
        # Preserve the previous flat package before migrating to the versioned layout.
        $legacy = @(Get-ChildItem -LiteralPath $stageRoot -File | Where-Object Name -in @('RefreshShop.dll','mod_manifest.json'))
        if ($legacy.Count) {
            $backup = Join-Path $root ('release\staging-backups\' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
            New-Item -ItemType Directory -Path $backup -Force | Out-Null
            foreach ($file in $legacy) { Move-Item -LiteralPath $file.FullName -Destination $backup }
        }
    }
    if (Test-Path -LiteralPath $staging) { Assert-Package $staging }
    New-Item -ItemType Directory -Path $stageRoot -Force | Out-Null
    Copy-Item -LiteralPath $package -Destination $stageRoot -Recurse -Force
    Assert-Package $staging -CheckVersion
}
if ($Deploy) {
    if (!$GameDir) { $GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2' }
    if (!(Test-Path -LiteralPath (Join-Path $GameDir 'SlayTheSpire2.exe'))) { throw 'Provide -GameDir or STS2_GAME_DIR.' }
    if (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) { throw 'Exit the game before deploying.' }
    $target = Join-Path $GameDir 'mods\RefreshShop'
    if (Test-Path -LiteralPath $target) {
        $backup = Join-Path $root ('release\deploy-backups\' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
        New-Item -ItemType Directory -Path $backup -Force | Out-Null
        Copy-Item -LiteralPath $target -Destination $backup -Recurse
        $allowed = @('RefreshShop.dll','mod_manifest.json') + @($targets | ForEach-Object { "bin\$_\RefreshShop.Impl.dll" })
        $unknown = @(Get-ChildItem -LiteralPath $target -Recurse -File | Where-Object { [IO.Path]::GetRelativePath($target, $_.FullName) -notin $allowed })
        if ($unknown.Count) { throw 'Deployment contains unrecognized files; inspect backup before replacing.' }
    }
    New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $staging -Destination (Split-Path $target -Parent) -Recurse -Force
    Assert-Package $target -CheckVersion
    foreach ($file in Get-ChildItem -LiteralPath $staging -Recurse -File) {
        $destination = Join-Path $target ([IO.Path]::GetRelativePath($staging, $file.FullName))
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) { throw "Deployment hash mismatch: $destination" }
    }
    Write-Host "Local deployment: $target"
}
if ($Archive) {
    $archivePath = Join-Path $root ('release\RefreshShop_v' + $manifest.version + '.zip')
    if (Test-Path -LiteralPath $archivePath) { throw "Archive exists; preserve it: $archivePath" }
    New-Item -ItemType Directory -Path (Split-Path $archivePath -Parent) -Force | Out-Null
    Compress-Archive -LiteralPath $staging -DestinationPath $archivePath
    Write-Host "Local archive: $archivePath"
}
Write-Host "Built $($manifest.version): $package. Stage=$Stage Deploy=$Deploy Archive=$Archive"
