# Windows PowerShell 5.1 —— CodexEnv 离线回归测试（全隔离临时目录，不触碰真实 v2rayN）
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\CodexEnvTests.ps1

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '..\dist\V2rayNSwitch.exe')).Path
$asm = [Reflection.Assembly]::LoadFrom($exe)

$tV2 = $asm.GetType('V2rayNSwitch.V2Config', $true)
$tCodex = $asm.GetType('V2rayNSwitch.CodexEnv', $true)
$staticAll = [Reflection.BindingFlags]'Public,NonPublic,Static'

function Assert-Cond($ok, [string]$name) {
    if (-not $ok) { throw "FAIL: $name" }
    Write-Host "PASS $name"
}

function Invoke-Static($type, [string]$name, [object[]]$argList) {
    $m = $type.GetMethod($name, $staticAll)
    if ($null -eq $m) { throw "Missing method $($type.Name).$name" }
    return $m.Invoke($null, $argList)
}

function Set-Field($type, [string]$name, $val) {
    $type.GetField($name, $staticAll).SetValue($null, $val)
}

function Get-Field($type, [string]$name) {
    return $type.GetField($name, $staticAll).GetValue($null)
}

$tmpRoot = Join-Path $env:TEMP ('v2ns-codex-test-' + [guid]::NewGuid().ToString('N'))
$guiDir = Join-Path $tmpRoot 'guiConfigs'
$binDir = Join-Path $tmpRoot 'binConfigs'
New-Item -ItemType Directory -Path $guiDir, $binDir -Force | Out-Null

$guiPath = Join-Path $guiDir 'guiNConfig.json'
$binPath = Join-Path $binDir 'config.json'
$nodesPath = Join-Path $binDir 'velo-nodes.conf'

$origApp = Get-Field $tV2 'AppDir'
$origGui = Get-Field $tV2 'GuiConfigPath'
$origBin = Get-Field $tV2 'BinConfigPath'
$origNodes = Get-Field $tV2 'NodesConfPath'

try {
    $tCore = $asm.GetType('V2rayNSwitch.Core', $true)
    $origAiBlock = $tCore.GetField('AiBlockEnabled', $staticAll).GetValue($null)
    Set-Field $tCore 'AiBlockEnabled' $false
    Set-Field $tV2 'AppDir' $tmpRoot
    Set-Field $tV2 'GuiConfigPath' $guiPath
    Set-Field $tV2 'BinConfigPath' $binPath
    Set-Field $tV2 'NodesConfPath' $nodesPath
    Invoke-Static $tCodex 'InvalidateCache' @()

    # 1. Missing / corrupt guiNConfig -> ReadFailed
    $stMissing = $tCodex.GetMethod('Inspect', [Type[]]@()).Invoke($null, @())
    Assert-Cond ($stMissing.ReadFailed -and (-not $stMissing.AllOk)) 'inspect missing file sets ReadFailed'
    Assert-Cond ($stMissing.Summary() -match '失败') 'missing file summary mentions failure'

    [IO.File]::WriteAllText($guiPath, '{bad json', [Text.UTF8Encoding]::new($false))
    $stBad = $tCodex.GetMethod('Inspect', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ($stBad.ReadFailed -and (-not $stBad.AllOk)) 'inspect corrupt json sets ReadFailed'

    # 2. IsDoHUrlList
    Assert-Cond (Invoke-Static $tCodex 'IsDoHUrlList' @('https://dns.google/dns-query')) 'IsDoHUrlList detects https'
    Assert-Cond (Invoke-Static $tCodex 'IsDoHUrlList' @('http://example.invalid/dns-query')) 'IsDoHUrlList detects http'
    Assert-Cond (-not (Invoke-Static $tCodex 'IsDoHUrlList' @('223.5.5.5, 119.29.29.29, tcp://119.29.29.29'))) 'IsDoHUrlList allows plain/tcp DNS'
    Assert-Cond (-not (Invoke-Static $tCodex 'IsDoHUrlList' @(''))) 'IsDoHUrlList handles empty'

    # 3. HasAiRulesAtTop & PutAiRulesFirst
    $openAiRules = [string[]](Get-Field $tCodex 'AiRules')
    $mHasTop = $tCodex.GetMethod('HasAiRulesAtTop', $staticAll)
    $mPutFirst = $tCodex.GetMethod('PutAiRulesFirst', $staticAll)

    $withHeader = "`r`n# user header comment`r`n" + ($openAiRules -join "`r`n") + "`r`nDOMAIN-SUFFIX,example.invalid,DIRECT`r`n"
    Assert-Cond ($mHasTop.Invoke($null, @($withHeader))) 'HasAiRulesAtTop ignores leading blanks and comments'

    $partialRules = ($openAiRules[0..5] -join "`n")
    Assert-Cond (-not $mHasTop.Invoke($null, @($partialRules))) 'HasAiRulesAtTop rejects incomplete list'

    $userRulesCrlf = "# custom block`r`nDOMAIN-SUFFIX,openai.com,proxy`r`nDOMAIN-SUFFIX,a.invalid,DIRECT`r`n`r`n# second block`r`nDOMAIN-SUFFIX,b.invalid,proxy`r`n"
    $placed1 = [string]$mPutFirst.Invoke($null, @($userRulesCrlf))
    $placed2 = [string]$mPutFirst.Invoke($null, @($placed1))
    Assert-Cond ($mHasTop.Invoke($null, @($placed1))) 'PutAiRulesFirst places all AI rules at top'
    Assert-Cond ($placed1.Contains("`r`n")) 'PutAiRulesFirst preserves CRLF'
    Assert-Cond ($placed1.Contains("# custom block") -and $placed1.Contains("`r`n`r`n# second block")) 'PutAiRulesFirst preserves comments and internal blank lines'
    Assert-Cond ($placed1 -eq $placed2) 'PutAiRulesFirst is idempotent'

    # 4. Complete valid guiNConfig + caching + edge states
    $rulesJson = ($openAiRules -join '\n') + '\nGEOIP,CN,DIRECT'
    $fullJson = @"
{
  "CoreBasicItem": {
    "DefFingerprint": "chrome",
    "VeloBlockQuic": "auto",
    "VeloRoutingRules": "$rulesJson"
  },
  "VeloDNSItem": {
    "SplitDnsEnabled": true,
    "Servers": "223.5.5.5, 119.29.29.29, tcp://119.29.29.29",
    "DomesticServers": "223.5.5.5, 119.29.29.29",
    "ForeignServers": "https://dns.google/dns-query, https://1.1.1.1/dns-query"
  },
  "TunModeItem": {
    "EnableTun": true,
    "AutoRoute": true,
    "StrictRoute": true,
    "EnableIPv6Address": false
  },
  "ClashUIItem": {
    "EnableIPv6": false
  },
  "Mux4RayItem": {
    "Concurrency": 8
  }
}
"@
    [IO.File]::WriteAllText($guiPath, $fullJson, [Text.UTF8Encoding]::new($false))
    Invoke-Static $tCodex 'InvalidateCache' @()

    $s1 = $tCodex.GetMethod('Inspect', [Type[]]@()).Invoke($null, @())
    $s2 = $tCodex.GetMethod('Inspect', [Type[]]@()).Invoke($null, @())
    Assert-Cond ($s1.AllOk -and $s1.DnsServersSafe -and (-not $s1.ReadFailed)) 'inspect full valid guiNConfig passes'
    Assert-Cond ([object]::ReferenceEquals($s1, $s2)) 'inspect caches identical instance when file unchanged'

    Invoke-Static $tCodex 'InvalidateCache' @()
    $s3 = $tCodex.GetMethod('Inspect', [Type[]]@()).Invoke($null, @())
    Assert-Cond (-not [object]::ReferenceEquals($s1, $s3)) 'InvalidateCache forces fresh read'

    # Legacy QUIC = on
    $legacyJson = $fullJson.Replace('"VeloBlockQuic": "auto"', '"VeloBlockQuic": "on"')
    [IO.File]::WriteAllText($guiPath, $legacyJson, [Text.UTF8Encoding]::new($false))
    $sLegacy = $tCodex.GetMethod('Inspect', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ((-not $sLegacy.AllOk) -and $sLegacy.BlockQuic -and $sLegacy.IsLegacyQuicOnly) 'inspect detects legacy QUIC mode'

    # Poisoned VeloDNSItem.Servers with DoH URL
    $poisonJson = $fullJson.Replace('"Servers": "223.5.5.5, 119.29.29.29, tcp://119.29.29.29"', '"Servers": "https://dns.google/dns-query"')
    [IO.File]::WriteAllText($guiPath, $poisonJson, [Text.UTF8Encoding]::new($false))
    $sPoison = $tCodex.GetMethod('Inspect', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ((-not $sPoison.DnsServersSafe) -and (-not $sPoison.AllOk) -and ($sPoison.Summary() -match '基础DNS含DoH')) 'inspect flags poisoned DoH in Servers'

    # Empty ForeignServers with SplitDnsEnabled=true
    $noForeignJson = $fullJson.Replace('"ForeignServers": "https://dns.google/dns-query, https://1.1.1.1/dns-query"', '"ForeignServers": ""')
    [IO.File]::WriteAllText($guiPath, $noForeignJson, [Text.UTF8Encoding]::new($false))
    $sNoForeign = $tCodex.GetMethod('Inspect', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ((-not $sNoForeign.SplitDns) -and (-not $sNoForeign.AllOk)) 'inspect requires non-empty ForeignServers for SplitDns'

    # Restore valid guiNConfig for snapshot tests
    [IO.File]::WriteAllText($guiPath, $fullJson, [Text.UTF8Encoding]::new($false))

    # 5. InspectRuntime strict INI + velo-nodes.conf checks
    $ruleBody = $openAiRules -join "`r`n"
    $goodBin = @"
[General]
enable-ipv6 = false
block-quic = auto
mode = rule

[Rule]
$ruleBody
GEOIP,CN,DIRECT
FINAL,proxy

[DNS Server]
domestic = 223.5.5.5, 119.29.29.29
foreign = https://dns.google/dns-query, https://1.1.1.1/dns-query, via=proxy

[DNS Rule]
DOMAIN-SUFFIX,cn,domestic
FINAL,foreign

[Tun]
enable = true
ipv6 = block
"@
    $goodNodes = @"
[Proxy]
# comment line
NodeA = masque, "192.0.2.1", 443, fingerprint="chrome"
NodeB = mieru, "198.51.100.2", 443, fingerprint="chrome"
NodeC = vless, "203.0.113.3", 443, fingerprint="chrome"
"@
    [IO.File]::WriteAllText($binPath, $goodBin, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText($nodesPath, $goodNodes, [Text.UTF8Encoding]::new($false))
    Invoke-Static $tCodex 'InvalidateCache' @()

    $rt1 = $tCodex.GetMethod('InspectRuntime', [Type[]]@()).Invoke($null, @())
    $rt2 = $tCodex.GetMethod('InspectRuntime', [Type[]]@()).Invoke($null, @())
    Assert-Cond ($rt1.AllOk -and $rt1.ChromeNodes -eq 3 -and $rt1.TotalNodes -eq 3) 'InspectRuntime passes strict valid config + 3/3 nodes'
    Assert-Cond ([object]::ReferenceEquals($rt1, $rt2)) 'InspectRuntime caches unchanged files'

    # False positive guard: block-quic=on in [General] while comment/other section has block-quic=auto
    $badQuicBin = $goodBin.Replace('block-quic = auto', "# block-quic = auto`r`nblock-quic = on") + "`r`n[Other]`r`nblock-quic = auto`r`n"
    [IO.File]::WriteAllText($binPath, $badQuicBin, [Text.UTF8Encoding]::new($false))
    $rtBadQ = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ((-not $rtBadQ.Quic) -and ($rtBadQ.QuicMode -eq 'on') -and (-not $rtBadQ.AllOk)) 'InspectRuntime checks block-quic only inside [General]'

    # General enable-ipv6 = true fails Ipv6 even with [Tun] ipv6 = block
    $badV6Bin = $goodBin.Replace('enable-ipv6 = false', 'enable-ipv6 = true')
    [IO.File]::WriteAllText($binPath, $badV6Bin, [Text.UTF8Encoding]::new($false))
    $rtBadV6 = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond (-not $rtBadV6.Ipv6) 'InspectRuntime rejects General enable-ipv6=true'

    # DNS Server foreign without via=proxy on same line
    $badDnsBin = $goodBin.Replace('foreign = https://dns.google/dns-query, https://1.1.1.1/dns-query, via=proxy', "foreign = https://dns.google/dns-query`r`nother = 1.1.1.1, via=proxy")
    [IO.File]::WriteAllText($binPath, $badDnsBin, [Text.UTF8Encoding]::new($false))
    $rtBadDns = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond (-not $rtBadDns.Dns) 'InspectRuntime requires via=proxy on foreign line'

    # Missing FINAL,foreign in [DNS Rule]
    $badDnsRuleBin = $goodBin.Replace('FINAL,foreign', 'FINAL,domestic')
    [IO.File]::WriteAllText($binPath, $badDnsRuleBin, [Text.UTF8Encoding]::new($false))
    $rtBadDnsRule = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond (-not $rtBadDnsRule.Dns) 'InspectRuntime requires FINAL,foreign in [DNS Rule]'

    # Partial fingerprint coverage in velo-nodes.conf
    [IO.File]::WriteAllText($binPath, $goodBin, [Text.UTF8Encoding]::new($false))
    $partialNodes = $goodNodes.Replace('NodeC = vless, "203.0.113.3", 443, fingerprint="chrome"', 'NodeC = vless, "203.0.113.3", 443')
    [IO.File]::WriteAllText($nodesPath, $partialNodes, [Text.UTF8Encoding]::new($false))
    $rtPartialFp = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ((-not $rtPartialFp.Fingerprint) -and $rtPartialFp.ChromeNodes -eq 2 -and $rtPartialFp.TotalNodes -eq 3) 'InspectRuntime detects partial node fingerprint coverage (2/3)'

    # 6. Corrupt undo snapshot refused BEFORE touching v2rayN processes
    $snapPath = $guiPath + '.codex-before'
    [IO.File]::WriteAllText($snapPath, '{corrupted', [Text.UTF8Encoding]::new($false))
    $undoLogs = New-Object 'System.Collections.Generic.List[string]'
    $logCb = [Action[string]]{ param($m) $undoLogs.Add($m) }
    $undone = $tCodex.GetMethod('Undo', $staticAll).Invoke($null, @($logCb))
    Assert-Cond (-not $undone) 'Undo returns false on corrupt snapshot'
    Assert-Cond (($undoLogs -join ' ') -match '已损坏') 'Undo rejects corrupt snapshot before stopping v2rayN'
    Remove-Item $snapPath -Force

    # 7. EnsureUndoSnapshot atomic creation, reuse, and CleanupFreshSnapshot
    $mSnap = $tCodex.GetMethod('EnsureUndoSnapshot', $staticAll)
    $snapArgs = [object[]]@($null, $false)
    $snapOk1 = [bool]$mSnap.Invoke($null, $snapArgs)
    Assert-Cond ($snapOk1 -and [bool]$snapArgs[1] -and (Invoke-Static $tCodex 'HasUndoSnapshot' @())) 'EnsureUndoSnapshot creates fresh atomic snapshot'

    $snapArgs2 = [object[]]@($null, $false)
    $snapOk2 = [bool]$mSnap.Invoke($null, $snapArgs2)
    Assert-Cond ($snapOk2 -and (-not [bool]$snapArgs2[1])) 'EnsureUndoSnapshot preserves existing valid snapshot'

    Invoke-Static $tCodex 'CleanupFreshSnapshot' @()
    Assert-Cond (-not (Invoke-Static $tCodex 'HasUndoSnapshot' @())) 'CleanupFreshSnapshot removes fresh snapshot cleanly'

    # 8. Zero-restart PatchNodesFingerprint
    $rawNodes = "[Proxy]`r`n# note`r`nNode1 = masque, `"192.0.2.1`", 443`r`nNode2 = mieru, `"198.51.100.2`", 443, fingerprint=`"firefox`"`r`nNode3 = vless, `"203.0.113.3`", 443, fingerprint=`"chrome`"`r`n"
    $mPatchNodes = $tCodex.GetMethod('PatchNodesFingerprint', $staticAll)
    $pnArgs = [object[]]@($rawNodes, 0, 0)
    $patchedNodes = [string]$mPatchNodes.Invoke($null, $pnArgs)
    Assert-Cond ([int]$pnArgs[1] -eq 2 -and [int]$pnArgs[2] -eq 3) 'PatchNodesFingerprint patches 2/3 nodes'
    Assert-Cond ($patchedNodes.Contains('Node1 = masque, "192.0.2.1", 443, fingerprint="chrome"')) 'PatchNodesFingerprint appends missing fingerprint'
    Assert-Cond ($patchedNodes.Contains('Node2 = mieru, "198.51.100.2", 443, fingerprint="chrome"')) 'PatchNodesFingerprint replaces non-chrome fingerprint'
    Assert-Cond ($patchedNodes.Contains("`r`n")) 'PatchNodesFingerprint preserves CRLF'
    $pnArgs2 = [object[]]@($patchedNodes, 0, 0)
    $patchedNodes2 = [string]$mPatchNodes.Invoke($null, $pnArgs2)
    Assert-Cond ([int]$pnArgs2[1] -eq 0 -and $patchedNodes2 -eq $patchedNodes) 'PatchNodesFingerprint is idempotent'

    # 9. Zero-restart PatchBinConfig (direct->rule, global kept, [Host]/[Proxy Group] preserved)
    $rawBin = @"
[General]
loglevel = error
enable-ipv6 = true
block-quic = on
mode = direct
api-listen = 127.0.0.1:30813

[Host]
dns.google = 8.8.8.8

[Proxy Group]
proxy = select, external="nodes.conf"

[Rule]
GEOIP,CN,DIRECT
FINAL,proxy

[DNS Server]
foreign = https://dns.google/dns-query

[DNS Rule]
DOMAIN-SUFFIX,cn,domestic
FINAL,domestic

[Tun]
enable = false
address = 172.19.0.1/24
ipv6 = true
"@
    $patchedBin = [string](Invoke-Static $tCodex 'PatchBinConfig' @($rawBin))
    $patchedBin2 = [string](Invoke-Static $tCodex 'PatchBinConfig' @($patchedBin))
    Assert-Cond ($patchedBin -eq $patchedBin2) 'PatchBinConfig is idempotent'
    Assert-Cond ($patchedBin.Contains('dns.google = 8.8.8.8') -and $patchedBin.Contains('external="nodes.conf"')) 'PatchBinConfig preserves Host and Proxy Group'
    Assert-Cond ($patchedBin.Contains('mode = rule')) 'PatchBinConfig switches direct mode to rule'
    Assert-Cond ($patchedBin.Contains('address = 172.19.0.1/24')) 'PatchBinConfig preserves existing Tun keys'

    $globalBin = $rawBin.Replace('mode = direct', 'mode = global')
    $patchedGlobalBin = [string](Invoke-Static $tCodex 'PatchBinConfig' @($globalBin))
    Assert-Cond ($patchedGlobalBin.Contains('mode = global')) 'PatchBinConfig keeps global mode untouched'

    [IO.File]::WriteAllText($binPath, $patchedBin, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText($nodesPath, $patchedNodes, [Text.UTF8Encoding]::new($false))
    $rtPatched = $tCodex.GetMethod('InspectRuntime', [Type[]]@([bool])).Invoke($null, @($true))
    Assert-Cond ($rtPatched.AllOk -and $rtPatched.ChromeNodes -eq 3 -and $rtPatched.TotalNodes -eq 3) 'Patched binConfig + nodes pass strict InspectRuntime'

    # 10. IsOpenAiHost + LiveRulesHaveAiAtTop
    Assert-Cond (Invoke-Static $tCodex 'IsOpenAiHost' @('api.openai.com')) 'IsOpenAiHost matches api.openai.com'
    Assert-Cond (Invoke-Static $tCodex 'IsOpenAiHost' @('chatgpt.com')) 'IsOpenAiHost matches chatgpt.com'
    Assert-Cond (Invoke-Static $tCodex 'IsOpenAiHost' @('openai-api.arkoselabs.com')) 'IsOpenAiHost matches exact DOMAIN arkoselabs'
    Assert-Cond (-not (Invoke-Static $tCodex 'IsOpenAiHost' @('sub.openai-api.arkoselabs.com'))) 'IsOpenAiHost respects exact DOMAIN rule'
    Assert-Cond (-not (Invoke-Static $tCodex 'IsOpenAiHost' @('notopenai.com'))) 'IsOpenAiHost rejects partial suffix'

    $tRuleEntry = $asm.GetType('V2rayNSwitch.VeloApi+RuleEntry', $true)
    $ruleListType = [System.Collections.Generic.List``1].MakeGenericType($tRuleEntry)
    $liveRules = [Activator]::CreateInstance($ruleListType)
    foreach ($line in $openAiRules) {
        $p = $line.Split(',')
        $entry = [Activator]::CreateInstance($tRuleEntry)
        $entry.Type = $p[0]; $entry.Payload = $p[1]; $entry.Proxy = $p[2]
        $liveRules.Add($entry)
    }
    Assert-Cond ($tCodex.GetMethod('LiveRulesHaveAiAtTop', $staticAll).Invoke($null, [object[]]@(,$liveRules))) 'LiveRulesHaveAiAtTop passes when top AI rules match'
    $extra = [Activator]::CreateInstance($tRuleEntry)
    $extra.Type = 'GEOIP'; $extra.Payload = 'CN'; $extra.Proxy = 'DIRECT'
    $liveRules.Insert(0, $extra)
    Assert-Cond (-not $tCodex.GetMethod('LiveRulesHaveAiAtTop', $staticAll).Invoke($null, [object[]]@(,$liveRules))) 'LiveRulesHaveAiAtTop rejects displaced rules'

    # 11. CodexCheck country & path tier classification
    $tCheck = $asm.GetType('V2rayNSwitch.CodexCheck', $true)
    Assert-Cond (Invoke-Static $tCheck 'IsOpenAiSupportedCountry' @('JP')) 'JP supported by OpenAI'
    Assert-Cond (-not (Invoke-Static $tCheck 'IsOpenAiSupportedCountry' @('HK'))) 'HK flagged unsupported by OpenAI'
    Assert-Cond (-not (Invoke-Static $tCheck 'IsOpenAiSupportedCountry' @('CN'))) 'CN flagged unsupported by OpenAI'
    $mTier = $tCheck.GetMethod('ClassifyPathTier', $staticAll)
    $tArgsJp = [object[]]@('JP', 180, '')
    $gJp = $mTier.Invoke($null, $tArgsJp).ToString()
    Assert-Cond ($gJp -eq 'Pass' -and $tArgsJp[2] -match '亚洲') 'ClassifyPathTier rates JP as Asia Pass'
    $tArgsDe = [object[]]@('DE', 300, '')
    $gDe = $mTier.Invoke($null, $tArgsDe).ToString()
    Assert-Cond ($gDe -eq 'Warn' -and $tArgsDe[2] -match '跨洲|欧洲') 'ClassifyPathTier warns on EU route'
    $tArgsHk = [object[]]@('HK', 50, '')
    $gHk = $mTier.Invoke($null, $tArgsHk).ToString()
    Assert-Cond ($gHk -eq 'Fail') 'ClassifyPathTier fails unsupported HK'

    Write-Host ''
    Write-Host '  CodexEnv 离线自检全部通过' -ForegroundColor Green
}
finally {
    Set-Field $tV2 'AppDir' $origApp
    Set-Field $tV2 'GuiConfigPath' $origGui
    Set-Field $tV2 'BinConfigPath' $origBin
    Set-Field $tV2 'NodesConfPath' $origNodes
    Invoke-Static $tCodex 'InvalidateCache' @()
    if (Test-Path $tmpRoot) { Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
