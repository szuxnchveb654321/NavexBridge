<#
NavexBridge 1.0 unified installer by Xxqt (Windows PowerShell, no Python required).

Questionable / AutoDailyTribes inspect Dalamud's loaded-plugin list. Dalamud gives
one loaded plugin exactly one InternalName, so satisfying those checks still needs
three loaded entries: NavexBridge plus two identity-only presences named vnavmesh
and MappingTheRealm. This one package/installer ships and registers all three.

Usage (fully exit Final Fantasy XIV first):
    install.cmd                            double-click: install + migrate
    powershell -ExecutionPolicy Bypass -File install.ps1
    ... -Remove                            remove the dev registrations
    ... -DryRun                            print planned changes only
    ... -Config X -Target Y -Force         test on copies
#>
[CmdletBinding()]
param(
    [string]$Config,
    [string]$Target,
    [switch]$Remove,
    [switch]$DryRun,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
if (-not $Root) { $Root = Split-Path -Parent $MyInvocation.MyCommand.Path }

$TargetRel = [ordered]@{
    'NavexBridge'     = 'NavexBridge.dll'
    'vnavmesh'        = 'Presence\vnavmesh\bin\Release\vnavmesh.dll'
    'MappingTheRealm' = 'Presence\MappingTheRealm\bin\Release\MappingTheRealm.dll'
}
$Nicknames = @{
    'NavexBridge'     = 'NavexBridge'
    'vnavmesh'        = 'NavexBridge presence'
    'MappingTheRealm' = 'NavexBridge presence'
}

function Get-Norm([string]$Path) {
    return [IO.Path]::GetFullPath($Path).TrimEnd('\').ToLowerInvariant()
}

function Get-Prop($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $p = $Object.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

function Get-GameRunning {
    try {
        $procs = @(Get-Process -Name 'ffxiv_dx11', 'ffxiv' -ErrorAction SilentlyContinue)
        return ($procs.Count -gt 0)
    } catch {
        return $false
    }
}

function Get-ManifestInternal([string]$DllPath) {
    try {
        $manifest = [IO.Path]::ChangeExtension($DllPath, '.json')
        if (-not [IO.File]::Exists($manifest)) { return $null }
        $j = [IO.File]::ReadAllText($manifest, [Text.Encoding]::UTF8) | ConvertFrom-Json
    } catch {
        return $null
    }
    $internal = [string](Get-Prop $j 'InternalName')
    $author = [string](Get-Prop $j 'Author')
    # Main plugin author is Xxqt. Presence manifests keep the upstream authors
    # and append ", Xxqt". Also accept the legacy identity-only authors so an
    # existing 0.2.x install is upgraded in place.
    if ($internal -eq 'NavexBridge' -and ($author -eq 'Xxqt' -or $author -eq '肥鱼')) { return $internal }
    $presenceAuthors = @{
        'vnavmesh'        = @('veyn, xan_0, Xxqt', 'NavexBridge', 'Xxqt')
        'MappingTheRealm' = @('kawaii, Knightmore, Taurenkey, NightmareXIV, Xxqt', 'NavexBridge', 'Xxqt')
    }
    if ($presenceAuthors.ContainsKey($internal) -and ($presenceAuthors[$internal] -contains $author)) {
        $desc = ([string](Get-Prop $j 'Description')) + ' ' + ([string](Get-Prop $j 'Punchline'))
        if ($desc.Contains('NavexBridge')) { return $internal }
    }
    return $null
}

function Get-InternalOf([string]$Path, [string]$TargetDir) {
    $internal = Get-ManifestInternal $Path
    if ($internal) { return $internal }
    if ($TargetDir) {
        foreach ($name in $TargetRel.Keys) {
            $known = [IO.Path]::GetFullPath((Join-Path $TargetDir ([string]$TargetRel[$name])))
            if ((Get-Norm $Path) -eq (Get-Norm $known)) { return $name }
        }
    }
    return $null
}

function Get-ListHolder($Object, [string]$Key) {
    $prop = $Object.PSObject.Properties[$Key]
    if ($null -eq $prop) {
        $holder = New-Object psobject -Property @{}
        $holder | Add-Member -MemberType NoteProperty -Name '$values' -Value $null
        $Object | Add-Member -MemberType NoteProperty -Name $Key -Value $holder
    } else {
        $holder = $prop.Value
    }
    $list = New-Object System.Collections.ArrayList
    $vp = $holder.PSObject.Properties['$values']
    if ($null -ne $vp -and $null -ne $vp.Value) {
        foreach ($v in @($vp.Value)) { [void]$list.Add($v) }
    }
    if ($null -eq $vp) {
        $holder | Add-Member -MemberType NoteProperty -Name '$values' -Value $list
    } else {
        $holder.'$values' = $list
    }
    return ,$list
}

function Get-FirstType($Values, [string]$Fallback) {
    foreach ($e in @($Values)) {
        $t = [string](Get-Prop $e '$type')
        if ($t) { return $t }
    }
    return $Fallback
}

function Get-BackupStamp {
    return (Get-Date).ToString('yyyyMMdd-HHmmss-ffffff')
}

function Write-ConfigFile([string]$Path, $Cfg) {
    $stamp = Get-BackupStamp
    $backup = "$Path.navexbridge-$stamp.bak"
    Copy-Item -LiteralPath $Path -Destination $backup -Force
    $text = $Cfg | ConvertTo-Json -Depth 100
    $tmp = "$Path.tmp-navexbridge"
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($tmp, $text, $utf8)
    Move-Item -LiteralPath $tmp -Destination $Path -Force
    return $backup
}

function Get-FileHashOrEmpty([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return '' }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-SourceEntries {
    $mainDir = $Root
    if (-not [IO.File]::Exists((Join-Path $Root 'NavexBridge.dll'))) {
        $candidate = Join-Path $Root 'bin\Release'
        if ([IO.File]::Exists((Join-Path $candidate 'NavexBridge.dll'))) { $mainDir = $candidate }
    }
    $entries = [ordered]@{}
    foreach ($name in @('NavexBridge.dll', 'NavexBridge.deps.json')) {
        $entries[$name] = Join-Path $mainDir $name
    }
    $json = Join-Path $mainDir 'NavexBridge.json'
    if (-not [IO.File]::Exists($json)) { $json = Join-Path $Root 'NavexBridge.json' }
    $entries['NavexBridge.json'] = $json
    foreach ($rel in @(
            'Presence\vnavmesh\bin\Release\vnavmesh.dll',
            'Presence\vnavmesh\bin\Release\vnavmesh.deps.json',
            'Presence\vnavmesh\bin\Release\vnavmesh.json',
            'Presence\MappingTheRealm\bin\Release\MappingTheRealm.dll',
            'Presence\MappingTheRealm\bin\Release\MappingTheRealm.deps.json',
            'Presence\MappingTheRealm\bin\Release\MappingTheRealm.json',
            'README.md',
            'install.cmd',
            'install.ps1',
            'uninstall.cmd')) {
        $entries[$rel] = Join-Path $Root $rel
    }
    return $entries
}

$appData = $env:APPDATA
if (-not $appData) { $appData = Join-Path $HOME 'AppData\Roaming' }
$configPath = $Config
if (-not $configPath) { $configPath = Join-Path $appData 'XIVLauncherCN\dalamudConfig.json' }
$configPath = [IO.Path]::GetFullPath($configPath)

if ($Target) {
    $targetDir = [IO.Path]::GetFullPath($Target)
} elseif ($Config) {
    $targetDir = Join-Path ([IO.Path]::GetDirectoryName($configPath)) 'NavexBridge-package'
} else {
    $targetDir = Join-Path $appData 'XIVLauncherCN\NavexBridge\package'
}
$targetDir = [IO.Path]::GetFullPath($targetDir).TrimEnd('\')

if (-not [IO.File]::Exists($configPath)) {
    [Console]::Error.WriteLine("找不到 Dalamud 配置: $configPath")
    exit 2
}
if (-not $Force -and (Get-GameRunning)) {
    [Console]::Error.WriteLine('检测到游戏正在运行。请先完全退出游戏（不是只回主菜单），再重新运行本安装器。')
    exit 3
}

$payload = [ordered]@{}
if (-not $Remove) {
    $payload = Get-SourceEntries
    $missing = @()
    foreach ($rel in $payload.Keys) {
        if (-not [IO.File]::Exists([string]$payload[$rel])) { $missing += [string]$payload[$rel] }
    }
    if ($missing.Count -gt 0) {
        [Console]::Error.WriteLine("统一包不完整，缺少文件:`n  " + ($missing -join "`n  "))
        exit 4
    }
}

$rawText = [IO.File]::ReadAllText($configPath, [Text.Encoding]::UTF8)
$cfg = $rawText | ConvertFrom-Json

$locHolder = Get-Prop $cfg 'DevPluginLoadLocations'
if ($null -eq $locHolder) {
    $locHolder = New-Object psobject -Property @{}
    $cfg | Add-Member -MemberType NoteProperty -Name 'DevPluginLoadLocations' -Value $locHolder
}
$locValues = Get-ListHolder $cfg 'DevPluginLoadLocations'

$settings = Get-Prop $cfg 'DevPluginSettings'
if ($null -eq $settings) {
    $settings = New-Object psobject -Property @{}
    $cfg | Add-Member -MemberType NoteProperty -Name 'DevPluginSettings' -Value $settings
}

$profileObj = Get-Prop $cfg 'DefaultProfile'
if ($null -eq $profileObj) {
    $profileObj = New-Object psobject -Property @{}
    $cfg | Add-Member -MemberType NoteProperty -Name 'DefaultProfile' -Value $profileObj
}
$profileValues = Get-ListHolder $profileObj 'Plugins'

$locType = Get-FirstType $locValues 'Dalamud.Configuration.DevPluginLocationSettings, Dalamud'
$settingType = 'Dalamud.Configuration.Internal.DevPluginSettings, Dalamud'
foreach ($sp in @($settings.PSObject.Properties)) {
    $t = [string](Get-Prop $sp.Value '$type')
    if ($t) { $settingType = $t; break }
}
$profileType = Get-FirstType $profileValues 'Dalamud.Plugin.Internal.Profiles.ProfileModelV1+ProfileModelV1Plugin, Dalamud'
$listType = 'System.Collections.Generic.List`1[[System.String, System.Private.CoreLib]], System.Private.CoreLib'

$changes = New-Object System.Collections.ArrayList

# Find every dev entry of ours, including old paths used by earlier releases.
$oldPaths = @{}          # normalized path -> @(internal, original path)
foreach ($entry in @($locValues)) {
    $p = [string](Get-Prop $entry 'Path')
    if (-not $p) { continue }
    $internal = Get-InternalOf $p $targetDir
    if ($internal) { $oldPaths[(Get-Norm $p)] = @($internal, $p) }
}
foreach ($sp in @($settings.PSObject.Properties)) {
    $k = [string]$sp.Name
    $internal = Get-InternalOf $k $targetDir
    if ($internal -and -not $oldPaths.ContainsKey((Get-Norm $k))) {
        $oldPaths[(Get-Norm $k)] = @($internal, $k)
    }
}

if ($Remove) {
    $removedIds = @{}
    $removedPaths = @{}
    foreach ($k in @($oldPaths.Keys)) { $removedPaths[$k] = $true }
    foreach ($sp in @($settings.PSObject.Properties)) {
        $k = [string]$sp.Name
        if ($removedPaths.ContainsKey((Get-Norm $k))) {
            $guid = ([string](Get-Prop $sp.Value 'WorkingPluginId')).ToLowerInvariant()
            if ($guid) { $removedIds[$guid] = $true }
            $settings.PSObject.Properties.Remove($sp.Name)
            [void]$changes.Add("移除 dev 设置: $k")
        }
    }
    $before = $locValues.Count
    for ($i = $locValues.Count - 1; $i -ge 0; $i--) {
        $p = [string](Get-Prop $locValues[$i] 'Path')
        if ($p -and $removedPaths.ContainsKey((Get-Norm $p))) { $locValues.RemoveAt($i) }
    }
    if ($locValues.Count -ne $before) { [void]$changes.Add("移除 dev 启动位置: $($before - $locValues.Count) 条") }
    $before = $profileValues.Count
    for ($i = $profileValues.Count - 1; $i -ge 0; $i--) {
        $guid = ([string](Get-Prop $profileValues[$i] 'WorkingPluginId')).ToLowerInvariant()
        if ($guid -and $removedIds.ContainsKey($guid)) { $profileValues.RemoveAt($i) }
    }
    if ($profileValues.Count -ne $before) { [void]$changes.Add("移除 profile 启用项: $($before - $profileValues.Count) 条") }
    if ($changes.Count -eq 0) {
        Write-Output '没有找到可移除的 NavexBridge dev 注册。'
        exit 0
    }
    $changes | ForEach-Object { Write-Output $_ }
    if ($DryRun) {
        Write-Output 'dry-run：未写入。'
        exit 0
    }
    $backup = Write-ConfigFile $configPath $cfg
    Write-Output "已写入 $configPath"
    Write-Output "备份: $backup"
    Write-Output "注册已移除；安装目录留给你决定是否删除: $targetDir"
    exit 0
}

# 1) Copy the whole single package into its stable per-user destination.
$fileChanges = New-Object System.Collections.ArrayList
foreach ($rel in $payload.Keys) {
    $src = [string]$payload[$rel]
    $dst = Join-Path $targetDir ([string]$rel)
    if ((Get-Norm $src) -eq (Get-Norm $dst)) { continue }
    if ([IO.File]::Exists($dst) -and ((Get-FileHashOrEmpty $src) -eq (Get-FileHashOrEmpty $dst))) { continue }
    [void]$fileChanges.Add([string]$rel)
    if (-not $DryRun) {
        $parent = Split-Path -Parent $dst
        if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
        $tmp = "$dst.tmp-navexbridge"
        [IO.File]::WriteAllBytes($tmp, [IO.File]::ReadAllBytes($src))
        if ([IO.File]::Exists($dst)) { [IO.File]::Delete($dst) }
        [IO.File]::Move($tmp, $dst)
    }
}
if ($fileChanges.Count -gt 0) {
    $verb = if ($DryRun) { '将复制' } else { '已复制' }
    Write-Output "$verb $($fileChanges.Count) 个文件到 $targetDir`:"
    foreach ($rel in $fileChanges) { Write-Output ('  ' + $rel) }
}

# 2) Migrate legacy registrations and enable all three entries in one pass.
$desiredDll = [ordered]@{}
foreach ($internal in $TargetRel.Keys) {
    $desiredDll[$internal] = [IO.Path]::GetFullPath((Join-Path $targetDir ([string]$TargetRel[$internal])))
}
$desiredGuids = @{}
foreach ($internal in $desiredDll.Keys) {
    $dllNorm = Get-Norm ([string]$desiredDll[$internal])
    $guid = ''
    foreach ($sp in @($settings.PSObject.Properties)) {
        if ((Get-Norm ([string]$sp.Name)) -eq $dllNorm) {
            $guid = [string](Get-Prop $sp.Value 'WorkingPluginId')
            if ($guid) { break }
        }
    }
    if (-not $guid) {
        foreach ($ok in @($oldPaths.Keys)) {
            if ($oldPaths[$ok][0] -ne $internal -or $ok -eq $dllNorm) { continue }
            foreach ($sp in @($settings.PSObject.Properties)) {
                if ((Get-Norm ([string]$sp.Name)) -eq $ok) {
                    $candidate = [string](Get-Prop $sp.Value 'WorkingPluginId')
                    if ($candidate) { $guid = $candidate; break }
                }
            }
            if ($guid) { break }
        }
    }
    if (-not $guid) { $guid = [guid]::NewGuid().ToString() }
    $desiredGuids[$internal] = $guid
}

# Drop our old-path settings. Other plugins and the real installed vnavmesh /
# MappingTheRealm are never touched (their manifests are not ours).
$ownedGuids = @{}
foreach ($sp in @($settings.PSObject.Properties)) {
    $k = [string]$sp.Name
    $nk = Get-Norm $k
    if (-not $oldPaths.ContainsKey($nk)) { continue }
    $guid = ([string](Get-Prop $sp.Value 'WorkingPluginId')).ToLowerInvariant()
    if ($guid) { $ownedGuids[$guid] = $true }
    $internal = [string]$oldPaths[$nk][0]
    if ($nk -ne (Get-Norm ([string]$desiredDll[$internal]))) {
        $settings.PSObject.Properties.Remove($sp.Name)
        [void]$changes.Add("迁移/移除旧 dev 设置: $k")
    }
}
$desiredGuidSet = @{}
foreach ($g in $desiredGuids.Values) { $desiredGuidSet[$g.ToLowerInvariant()] = $true }
$staleIds = @{}
foreach ($g in $ownedGuids.Keys) {
    if (-not $desiredGuidSet.ContainsKey($g)) { $staleIds[$g] = $true }
}
if ($staleIds.Count -gt 0) {
    $before = $profileValues.Count
    for ($i = $profileValues.Count - 1; $i -ge 0; $i--) {
        $guid = ([string](Get-Prop $profileValues[$i] 'WorkingPluginId')).ToLowerInvariant()
        if ($guid -and $staleIds.ContainsKey($guid)) { $profileValues.RemoveAt($i) }
    }
    if ($profileValues.Count -ne $before) {
        [void]$changes.Add("清理重复的旧 profile 启用项: $($before - $profileValues.Count) 条")
    }
}
for ($i = $locValues.Count - 1; $i -ge 0; $i--) {
    $entry = $locValues[$i]
    if ($null -eq $entry) { continue }
    $p = [string](Get-Prop $entry 'Path')
    $np = ''
    if ($p) { $np = Get-Norm $p }
    if ($p -and $oldPaths.ContainsKey($np)) {
        $internal = [string]$oldPaths[$np][0]
        if ($np -ne (Get-Norm ([string]$desiredDll[$internal]))) {
            $locValues.RemoveAt($i)
            [void]$changes.Add("迁移/移除旧 dev 启动位置: $p")
        }
    }
}

foreach ($internal in $desiredDll.Keys) {
    $dll = [string]$desiredDll[$internal]
    $dn = Get-Norm $dll
    $loc = $null
    foreach ($e in @($locValues)) {
        $p = [string](Get-Prop $e 'Path')
        if ($p -and (Get-Norm $p) -eq $dn) { $loc = $e; break }
    }
    if ($null -eq $loc) {
        $newLoc = [pscustomobject][ordered]@{
            '$type' = $locType; 'Path' = $dll; 'IsEnabled' = $true; 'Nickname' = [string]$Nicknames[$internal]
        }
        [void]$locValues.Add($newLoc)
        [void]$changes.Add("登记 dev 启动位置: $internal -> $dll")
    } else {
        $nickname = [string](Get-Prop $loc 'Nickname')
        if (-not $nickname) { $nickname = [string]$Nicknames[$internal] }
        if (([string]$loc.Path -cne $dll) -or ($loc.IsEnabled -ne $true) -or ([string]$loc.Nickname -cne $nickname)) {
            $loc.Path = $dll
            $loc.IsEnabled = $true
            if ($null -eq $loc.PSObject.Properties['Nickname']) {
                $loc | Add-Member -MemberType NoteProperty -Name 'Nickname' -Value $nickname -Force
            } elseif ([string]$loc.Nickname -cne $nickname) {
                $loc.Nickname = $nickname
            }
            [void]$changes.Add("更新 dev 启动位置: $internal")
        }
    }

    $setting = $null
    $settingKey = $null
    foreach ($sp in @($settings.PSObject.Properties)) {
        if ((Get-Norm ([string]$sp.Name)) -eq $dn) { $setting = $sp.Value; $settingKey = [string]$sp.Name; break }
    }
    if ($null -eq $setting) {
        $settingKey = $dll
        $setting = [pscustomobject][ordered]@{
            '$type' = $settingType
            'StartOnBoot' = $true
            'NotifyForErrors' = $true
            'AutomaticReloading' = $true
            'WorkingPluginId' = [string]$desiredGuids[$internal]
            'DismissedValidationProblems' = [pscustomobject][ordered]@{ '$type' = $listType; '$values' = @() }
        }
        $settings | Add-Member -MemberType NoteProperty -Name $settingKey -Value $setting
        [void]$changes.Add("登记 dev 设置: $internal")
    }
    if (([string](Get-Prop $setting 'WorkingPluginId')).ToLowerInvariant() -ne ([string]$desiredGuids[$internal]).ToLowerInvariant()) {
        $setting | Add-Member -MemberType NoteProperty -Name 'WorkingPluginId' -Value ([string]$desiredGuids[$internal]) -Force
        [void]$changes.Add("更新 dev 设置 GUID: $internal")
    }
    if ((Get-Prop $setting 'StartOnBoot') -ne $true) {
        $setting | Add-Member -MemberType NoteProperty -Name 'StartOnBoot' -Value $true -Force
        [void]$changes.Add("启用开机自动加载: $internal")
    }
    $guidLower = ([string]$desiredGuids[$internal]).ToLowerInvariant()
    $profileEntry = $null
    foreach ($e in @($profileValues)) {
        if (([string](Get-Prop $e 'WorkingPluginId')).ToLowerInvariant() -eq $guidLower) { $profileEntry = $e; break }
    }
    if ($null -eq $profileEntry) {
        $newEntry = [pscustomobject][ordered]@{
            '$type' = $profileType; 'InternalName' = [string]$internal
            'WorkingPluginId' = [string]$desiredGuids[$internal]; 'IsEnabled' = $true
        }
        [void]$profileValues.Add($newEntry)
        [void]$changes.Add("启用 profile 插件: $internal")
    } else {
        if (([string](Get-Prop $profileEntry 'InternalName')) -cne [string]$internal -or (Get-Prop $profileEntry 'IsEnabled') -ne $true) {
            $profileEntry | Add-Member -MemberType NoteProperty -Name 'InternalName' -Value ([string]$internal) -Force
            $profileEntry | Add-Member -MemberType NoteProperty -Name 'IsEnabled' -Value $true -Force
            [void]$changes.Add("确保 profile 启用: $internal")
        }
    }
}

if (-not (Get-Prop $cfg 'DevMode')) {
    $cfg | Add-Member -MemberType NoteProperty -Name 'DevMode' -Value $true -Force
    [void]$changes.Add('设置 DevMode=true')
}
if ((Get-Prop $cfg 'ProfilesEnabled') -eq $false) {
    $cfg | Add-Member -MemberType NoteProperty -Name 'ProfilesEnabled' -Value $true -Force
    [void]$changes.Add('设置 ProfilesEnabled=true')
}

if ($changes.Count -gt 0) { $changes | ForEach-Object { Write-Output $_ } }
if ($DryRun) {
    Write-Output 'dry-run：未写入任何文件或配置。'
    exit 0
}
if ($changes.Count -eq 0 -and $fileChanges.Count -eq 0) {
    Write-Output '已经是统一包最新状态，无需修改。'
    exit 0
}
if ($changes.Count -gt 0) {
    $backup = Write-ConfigFile $configPath $cfg
    Write-Output "已写入 $configPath"
    Write-Output "备份: $backup"
}
Write-Output '安装完成。重新启动游戏后，在 /xlplugins 确认 NavexBridge 和两个 NavexBridge presence 均已加载；/nxb 不再提示身份占位未加载。'
exit 0
