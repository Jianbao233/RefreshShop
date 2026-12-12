param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Output,
    [switch]$Network
)
$ErrorActionPreference = 'Stop'
# Exported game packs may omit C# sources. The editor's Mono resource loader
# still opens their paths before binding types registered from the real sts2.dll.
# Provide only path markers in the disposable test project, after compilation.
$run = Join-Path $Output 'project'
$bin = '.godot\mono\temp\bin\Debug'
$runtime = Join-Path $run $bin
New-Item -ItemType Directory -Path $runtime | Out-Null
$entry = if ($Network) { 'NativePeer' } else { 'Runner' }
foreach ($file in @('project.godot', "$entry.tscn", "$entry.cs")) {
    Copy-Item -LiteralPath (Join-Path $Project $file) -Destination $run
}
Get-ChildItem -LiteralPath (Join-Path $Project $bin) -File -Filter 'RefreshShop.*' |
    Copy-Item -Destination $runtime
$markers = if ($Network) {
    'src/Core/Nodes/HoverTips/NMapPointHistoryHoverTip.cs'
} else {
    'src/Core/Nodes/GodotExtensions/NClickableControl.cs'
    'src/Core/Nodes/GodotExtensions/NButton.cs'
    'src/Core/Nodes/Screens/PauseMenu/NPauseMenuButton.cs'
    'addons/mega_text/MegaLabel.cs'
}
foreach ($path in $markers) {
    New-Item -ItemType File -Path (Join-Path $run $path) -Force | Out-Null
}
return $run
