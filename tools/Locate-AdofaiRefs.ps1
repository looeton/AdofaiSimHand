param(
    [string]$GameDir = "L:\Program Files (x86)\Steam\steamapps\common\A Dance of Fire and Ice",
    [switch]$Deploy
)

$ErrorActionPreference = "Stop"

$managed = Join-Path $GameDir "A Dance of Fire and Ice_Data\Managed"
$umm = Join-Path $managed "UnityModManager"

$required = @(
    (Join-Path $managed "Assembly-CSharp.dll"),
    (Join-Path $managed "UnityEngine.CoreModule.dll"),
    (Join-Path $managed "UnityEngine.AudioModule.dll"),
    (Join-Path $managed "UnityEngine.UI.dll"),
    (Join-Path $managed "UnityEngine.UIModule.dll"),
    (Join-Path $managed "UnityEngine.IMGUIModule.dll"),
    (Join-Path $managed "UnityEngine.InputLegacyModule.dll"),
    (Join-Path $managed "Unity.TextMeshPro.dll"),
    (Join-Path $managed "RDTools.dll"),
    (Join-Path $managed "SkyHook.Unity.dll"),
    (Join-Path $umm "UnityModManager.dll"),
    (Join-Path $umm "0Harmony.dll")
)

foreach ($dll in $required) {
    if (-not (Test-Path $dll)) {
        throw "Missing required ADOFAI assembly: $dll"
    }
}

$propsPath = Join-Path (Split-Path -Parent $PSScriptRoot) "Directory.Build.user.props"
$xml = @"
<Project>
  <PropertyGroup>
    <AdofaiGameDir>$GameDir</AdofaiGameDir>
  </PropertyGroup>
</Project>
"@
[System.IO.File]::WriteAllText($propsPath, $xml, [System.Text.UTF8Encoding]::new($false))
Write-Host "Verified ADOFAI references and wrote $propsPath"

if ($Deploy) {
    $root = Split-Path -Parent $PSScriptRoot
    $outDir = Join-Path $root "src\AdofaiSimHand.Mod\bin\Release\net481"
    $modDest = Join-Path $GameDir "Mods\AdofaiSimHand"
    if (-not (Test-Path $modDest)) { New-Item -ItemType Directory -Path $modDest -Force | Out-Null }
    Copy-Item (Join-Path $outDir "AdofaiSimHand.Core.dll") $modDest -Force
    Copy-Item (Join-Path $outDir "AdofaiSimHand.Mod.dll") $modDest -Force
    Copy-Item (Join-Path $root "src\AdofaiSimHand.Mod\Info.json") $modDest -Force
    Write-Host "Deployed AdofaiSimHand bundle to $modDest"
}
