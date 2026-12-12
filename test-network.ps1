param(
    [string]$GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2',
    [string]$GodotExe = 'D:\A-Developing\tools\Godot_v4.5.1\Godot_v4.5.1\Godot_v4.5.1-stable_mono_win64.exe',
    [switch]$OtherCharacterRelics,
    [switch]$Courier,
    [switch]$Effects,
    [switch]$Rejoin,
    [switch]$RejoinInShop,
    [switch]$CombatRound,
    [switch]$Fool,
    [switch]$VoteProtection,
    [string]$PackageDir
)
$ErrorActionPreference = 'Stop'
if ($RejoinInShop -and ($Rejoin -or $CombatRound)) { throw 'In-shop rejoin is a separate diagnostic; do not combine it with post-transition rejoin or combat.' }
if ($VoteProtection -and ($Rejoin -or $RejoinInShop -or $CombatRound -or $Effects -or $Courier -or $OtherCharacterRelics -or $Fool)) {
    throw 'Run -VoteProtection separately. It stops at the start of map travel.'
}
$testDir = Join-Path $PSScriptRoot 'tests\network'
$dataDir = Join-Path $GameDir 'data_sts2_windows_x86_64'
$gameVersion = (Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json).version.TrimStart('v')
if (!$PackageDir) {
    & (Join-Path $PSScriptRoot 'build.ps1')
    $PackageDir = Join-Path $PSScriptRoot '.publish\package\RefreshShop'
}
$PackageDir = (Resolve-Path -LiteralPath $PackageDir).Path
$modDll = Join-Path $PackageDir 'RefreshShop.dll'
$manifest = Get-Content -LiteralPath (Join-Path $PackageDir 'mod_manifest.json') -Raw | ConvertFrom-Json
if ($manifest.id -ne 'RefreshShop' -or $manifest.affects_gameplay -ne $false) { throw 'Single-install handshake requires a non-gameplay RefreshShop package.' }
foreach ($file in @($modDll, (Join-Path $PackageDir 'bin\g0.113.0\RefreshShop.Impl.dll'))) {
    if ([Reflection.AssemblyName]::GetAssemblyName($file).Version.ToString(3) -ne $manifest.version) { throw "Package version mismatch: $file" }
}
dotnet build (Join-Path $testDir 'RefreshShop.NetworkTests.csproj') "-p:GameDataDir=$dataDir" --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Network harness build failed' }
$output = Join-Path ([IO.Path]::GetTempPath()) ('RefreshShopENetTests-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $output | Out-Null
$runDir = & (Join-Path $PSScriptRoot 'tests\New-TestProject.ps1') -Project $testDir -Output $output -Network
$results = @()
foreach ($installedRole in @('host','client')) {
    $scenario = Join-Path $output ($installedRole + '-only')
    New-Item -ItemType Directory -Path $scenario | Out-Null
    $probe = [Net.Sockets.UdpClient]::new(0)
    $port = $probe.Client.LocalEndPoint.Port
    $probe.Dispose()
    $processes = @()
    try {
        foreach ($role in @('host','client')) {
            $info = [Diagnostics.ProcessStartInfo]::new($GodotExe)
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
            foreach ($arg in @('--path',$runDir,'--headless','--audio-driver','Dummy','--log-file',(Join-Path $scenario ($role + '.log')))) { $info.ArgumentList.Add($arg) }
            $info.Environment['REFRESHSHOP_GAME_PACK'] = Join-Path $GameDir 'SlayTheSpire2.pck'
            $info.Environment['REFRESHSHOP_TEST_BIN'] = Join-Path $testDir '.godot\mono\temp\bin\Debug'
            $info.Environment['REFRESHSHOP_PEER_DIR'] = $scenario
            $info.Environment['REFRESHSHOP_PEER_ROLE'] = $role
            $info.Environment['REFRESHSHOP_PEER_PORT'] = "$port"
            $info.Environment['REFRESHSHOP_PEER_INSTALLED_ROLE'] = $installedRole
            $info.Environment['REFRESHSHOP_PEER_OTHER_RELICS'] = $OtherCharacterRelics.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_COURIER'] = $Courier.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_EFFECTS'] = $Effects.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_REJOIN'] = $Rejoin.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_REJOIN_IN_SHOP'] = $RejoinInShop.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_COMBAT_ROUND'] = $CombatRound.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_FOOL'] = $Fool.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_VOTE_PROTECTION'] = $VoteProtection.IsPresent.ToString()
            $info.Environment['REFRESHSHOP_PEER_GAME_VERSION'] = $gameVersion
            $info.Environment['REFRESHSHOP_PEER_MOD_DLL'] = $(if ($role -eq $installedRole) { $modDll } else { '' })
            $process = [Diagnostics.Process]::Start($info)
            $processes += $process
            if ($role -eq 'host') {
                $deadline = [DateTime]::UtcNow.AddSeconds(20)
                while (!(Test-Path -LiteralPath (Join-Path $scenario 'host-listening'))) {
                    if ($process.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw "Host failed to start: $scenario" }
                    Start-Sleep -Milliseconds 100
                }
            }
        }
        foreach ($process in $processes) {
            if (!$process.WaitForExit(45000)) { throw "Network test timed out: $scenario" }
            if ($process.ExitCode -ne 0) { throw "Network test failed: $scenario" }
        }
        foreach ($role in @('host','client')) {
            $result = Get-Content -LiteralPath (Join-Path $scenario ($role + '-result.json')) -Raw | ConvertFrom-Json
            if (!$result.pass) { throw "Network assertion failed: $scenario" }
            if (Select-String -LiteralPath (Join-Path $scenario ($role + '.log')) -Pattern '^(ERROR:|\[ERROR\])') { throw "Unexpected runtime errors: $scenario" }
            $results += [pscustomobject]@{ installedRole = $installedRole; result = $result }
        }
    }
    finally {
        foreach ($process in $processes) { if (!$process.HasExited) { $process.Kill() }; $process.Dispose() }
    }
}
$rejoinDiagnostics = @()
foreach ($installedRole in @('host','client')) {
    $rejoinFile = Join-Path $output ($installedRole + '-only\client-rejoin-result.json')
    if (Test-Path -LiteralPath $rejoinFile) {
        $diagnostic = Get-Content -LiteralPath $rejoinFile -Raw | ConvertFrom-Json
        $rejoinDiagnostics += [pscustomobject]@{ installedRole = $installedRole; result = $diagnostic }
    }
}
$preserved = if ($rejoinDiagnostics.Count -gt 0) { @($rejoinDiagnostics | Where-Object { $_.result.ownsPlayer -and !$_.result.ownerStatePreserved }).Count -eq 0 } else { $null }
$report = [pscustomobject]@{ pass = $true; diagnosticOnly = $RejoinInShop.IsPresent; completeOwnerStatePreserved = $preserved; rejoinDiagnostics = $rejoinDiagnostics; otherCharacterRelics = $OtherCharacterRelics.IsPresent; courier = $Courier.IsPresent; effects = $Effects.IsPresent; combatRound = $CombatRound.IsPresent; fool = $Fool.IsPresent; rejoin = $Rejoin.IsPresent; rejoinInShop = $RejoinInShop.IsPresent; gameSha256 = (Get-FileHash -LiteralPath (Join-Path $dataDir 'sts2.dll')).Hash; modSha256 = (Get-FileHash -LiteralPath $modDll).Hash; scenarios = $results }
$report | Add-Member -NotePropertyName gameVersion -NotePropertyValue $gameVersion
$report | Add-Member -NotePropertyName modVersion -NotePropertyValue $manifest.version
$report | Add-Member -NotePropertyName voteProtection -NotePropertyValue $VoteProtection.IsPresent
$report | Add-Member -NotePropertyName modImplementationSha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $PackageDir 'bin\g0.113.0\RefreshShop.Impl.dll')).Hash
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
$report | ConvertTo-Json -Depth 10
Write-Host "Evidence: $output"
