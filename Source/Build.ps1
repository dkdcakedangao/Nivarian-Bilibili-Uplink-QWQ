param(
    [string]$RimWorldDir = $(if ($env:RIMWORLD_DIR) { $env:RIMWORLD_DIR } else { 'E:\steam\steamapps\common\RimWorld' }),
    [string]$NivarianDir = (Join-Path $PSScriptRoot '../../Nivarian Race'),
    [string]$HarmonyDir = $(if ($env:HARMONY_MOD_DIR) { $env:HARMONY_MOD_DIR } else { 'E:\steam\steamapps\workshop\content\294100\2009463077' }),
    [string]$DotNet = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($DotNet)) {
    $localDotNet = Join-Path $PSScriptRoot '../../.serena/tools/dotnet10/dotnet.exe'
    $DotNet = if (Test-Path -LiteralPath $localDotNet) { (Resolve-Path -LiteralPath $localDotNet).Path } else { 'dotnet' }
}

$RimWorldDir = (Resolve-Path -LiteralPath $RimWorldDir).Path
$NivarianDir = (Resolve-Path -LiteralPath $NivarianDir).Path
$HarmonyAssemblyPath = (Resolve-Path -LiteralPath (Join-Path $HarmonyDir '1.7/Assemblies/0Harmony.dll')).Path

& $DotNet build (Join-Path $PSScriptRoot '1.7/NivarianBilibiliUplink.csproj') -c Release "-p:RimWorldDir=$RimWorldDir" "-p:NivarianDir=$NivarianDir" "-p:HarmonyAssemblyPath=$HarmonyAssemblyPath"
if ($LASTEXITCODE -ne 0) { throw 'RimWorld 1.7 build failed.' }
