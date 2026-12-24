<#
.SYNOPSIS
  Run AssetRipper 2.0.0 headlessly on 127.0.0.1 with explicit Unity-friendly settings.

.DESCRIPTION
  Applies POST /Settings/Update BEFORE /LoadFolder and /Export/UnityProject so AssetRipper
  does not silently fall back to Hybrid DLL mode, AutoSafe C#, or Default audio.
  Always pass original, unmodified game binaries (never mobwind/edited DLLs).

.EXAMPLE
  .\scripts\export-assetripper.ps1 `
    -AssetRipperExe "C:\tools\AssetRipper\AssetRipper.GUI.Free.exe" `
    -SourceDir ".\work\apks-extract" `
    -DestDir ".\work\assetripper-export-full"
#>
param(
    [Parameter(Mandatory = $true)][string]$AssetRipperExe,
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$DestDir,
    [string]$LogDir = '',
    [int]$Port = 18119,
    [ValidateSet('Decompiled', 'Hybrid', 'DllExportWithRenaming', 'DllExportWithoutRenaming')]
    [string]$ScriptExportMode = 'Decompiled',
    [ValidateSet('Yaml', 'Native', 'Default', 'PreferWav')]
    [string]$AudioExportFormat = 'PreferWav',
    [ValidateSet('Yaml', 'Native', 'Texture2D')]
    [string]$SpriteExportMode = 'Yaml',
    [ValidateSet('Dummy', 'Yaml', 'Decompile')]
    [string]$ShaderExportMode = 'Dummy',
    [ValidateSet('Level0', 'Level1', 'Level2', 'Level3')]
    [string]$ScriptContentLevel = 'Level2',
    [ValidateSet('GroupByAssetType', 'GroupByBundleName', 'DirectExport')]
    [string]$BundledAssetsExportMode = 'DirectExport',
    [string]$ScriptLanguageVersion = 'CSharp9_0'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $AssetRipperExe)) { throw "AssetRipper executable not found: $AssetRipperExe" }
if (-not (Test-Path $SourceDir))      { throw "Source folder not found: $SourceDir" }

if (-not $LogDir) { $LogDir = Join-Path (Split-Path -Parent $DestDir) 'assetripper-logs' }
New-Item -ItemType Directory -Force -Path $DestDir, $LogDir | Out-Null

$srvLog  = Join-Path $LogDir 'assetripper-server.log'
$srvErr  = Join-Path $LogDir 'assetripper-server.err.log'
$setLog  = Join-Path $LogDir 'ar-settings.log'
$loadLog = Join-Path $LogDir 'ar-load.log'
$expLog  = Join-Path $LogDir 'ar-export.log'
$base    = "http://127.0.0.1:$Port"

$proc = Start-Process -FilePath $AssetRipperExe `
    -ArgumentList '--headless', '--port', "$Port" `
    -RedirectStandardOutput $srvLog `
    -RedirectStandardError $srvErr `
    -PassThru -WindowStyle Hidden

Write-Output "AR PID=$($proc.Id) Port=$Port"
try {
    $ok = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 1
        try {
            $null = Invoke-WebRequest -Uri "$base/" -UseBasicParsing -TimeoutSec 2
            $ok = $true
            break
        } catch {}
    }
    if (-not $ok) { throw 'AssetRipper HTTP server did not start within 60s' }
    Write-Output 'AR listening'

    # Omit PublicizeAssemblies so it stays False (prevents MonoBehaviour field corruption).
    $settingsCode = curl.exe -s -S -o $setLog -w '%{http_code}' -X POST `
        -d "ScriptExportMode=$ScriptExportMode" `
        -d "ScriptContentLevel=$ScriptContentLevel" `
        -d "AudioExportFormat=$AudioExportFormat" `
        -d "ImageExportFormat=Png" `
        -d "LightmapTextureExportFormat=Yaml" `
        -d "SpriteExportMode=$SpriteExportMode" `
        -d "ShaderExportMode=$ShaderExportMode" `
        -d "TextExportMode=Parse" `
        -d "ScriptLanguageVersion=$ScriptLanguageVersion" `
        -d "BundledAssetsExportMode=$BundledAssetsExportMode" `
        -d "PreferOriginalTextureExtension=on" `
        -d "DefaultVersion=0.0.0a0" `
        -d "TargetVersion=0.0.0a0" `
        "$base/Settings/Update"
    Write-Output "Settings/Update http=$settingsCode"
    if ($settingsCode -notmatch '^(200|204|302)$') { throw "Settings/Update failed: http=$settingsCode" }

    $t0 = Get-Date
    $load = curl.exe -s -S -o $loadLog -w '%{http_code}' -X POST --data-urlencode "Path=$SourceDir" "$base/LoadFolder"
    $t1 = Get-Date
    Write-Output ("LoadFolder http={0} seconds={1}" -f $load, [math]::Round(($t1 - $t0).TotalSeconds, 1))
    if ($load -notmatch '^(200|204|302)$') { throw "LoadFolder failed: http=$load" }

    $t0 = Get-Date
    $exp = curl.exe -s -S -o $expLog -w '%{http_code}' -X POST --data-urlencode "Path=$DestDir" "$base/Export/UnityProject"
    $t1 = Get-Date
    Write-Output ("Export http={0} seconds={1}" -f $exp, [math]::Round(($t1 - $t0).TotalSeconds, 1))
    if ($exp -notmatch '^(200|204|302)$') { throw "Export failed: http=$exp" }
    Write-Output 'DONE'
} finally {
    try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
}
