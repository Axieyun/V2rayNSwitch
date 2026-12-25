<#
  脱敏扫描 —— 判断一段文本 / 一个 zip 里有没有「真实 IP」

  ## 为什么单独抽出来

  这套判断逻辑现在散在三处（regress.ps1 第 7 节、release.ps1 的 zip 复查、
  以及 Python 那个 leak.py），三份实现已经漂了：release.ps1 第一版把
  `4.9.5.0`（版本号）、`198.18.0.2`（Clash 自己的 fake-ip 网段）、
  `9.9.9.9`（公共 DNS）全报成了泄漏。

  **误报和漏报一样有害** —— 误报多了，人就会忽略告警，那等于没有告警。

  所以抽成一份，其他地方都调它。

  用法：
      tools\leakscan.ps1 -Path dist                     # 扫目录
      tools\leakscan.ps1 -Zip dist\Clash-Switch-v4.9.5.zip
      tools\leashscan.ps1 -Text "some text"             # 扫一段文本

  退出码：0 干净 / 1 有泄漏
#>

param(
    [string]$Path,
    [string]$Zip,
    [string]$Text
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------
# 白名单：这些**不是隐私**
# ---------------------------------------------------------------------

# 公共 DNS / 知名解析器 —— 是产品配置的一部分
$PUBLIC_DNS = @(
    '1.1.1.1', '1.0.0.1',                      # Cloudflare
    '8.8.8.8', '8.8.4.4',                      # Google
    '9.9.9.9', '149.112.112.112',              # Quad9
    '223.5.5.5', '223.6.6.6',                  # 阿里
    '119.29.29.29', '119.28.28.28',            # 腾讯
    '114.114.114.114', '114.114.115.115',      # 114DNS
    '180.76.76.76',                            # 百度
    '180.184.1.1', '180.184.2.2',              # 字节
    '208.67.222.222', '208.67.220.220',        # OpenDNS
    '77.88.8.8', '77.88.8.1'                   # Yandex
)

# 公共 AI 厂商公布的分流 IP 网段基址（来自 Anthropic 的 Clash 规则，用于 AI 分流 IP-CIDR）
# 这些是厂商公开的网段地址，不是个人隐私
$PUBLIC_AI_RULE_NETS = @(
    '34.8.0.0', '160.79.104.0',                # Anthropic
    '153.61.208.0', '153.61.224.0'             # Anthropic
)

# Clash 的 fake-ip 默认网段 —— 这是本地虚拟地址，不是真实出口
# 198.18.0.0/15 是 RFC 2544 的 benchmark 网段，Clash 拿它做 fake-ip
$FAKE_IP_NETS = @('198.18.0.0/15', '198.19.0.0/16')

function Test-IsFakeIp {
    param([int]$a, [int]$b)
    # 198.18.x.x ~ 198.19.x.x
    if ($a -eq 198 -and ($b -eq 18 -or $b -eq 19)) { return $true }
    return $false
}

function Test-IsIgnorable {
    param([string]$ip)

    if ($PUBLIC_DNS -contains $ip) { return $true }
    if ($PUBLIC_AI_RULE_NETS -contains $ip) { return $true }

    $q = $ip.Split('.')
    if ($q.Length -ne 4) { return $true }

    $a = [int]$q[0]; $b = [int]$q[1]; $c = [int]$q[2]; $d = [int]$q[3]

    # 任一段超 255 → 不是合法 IP（末段 400 这种）
    foreach ($x in $q) { if ([int]$x -gt 255) { return $true } }

    # ---- 版本号形态 ----
    # 形如 X.Y.Z.0 且 Z 很小的，基本是程序版本号（不是网段地址）
    # 判据：末段 == 0 且第三段 <= 20（版本号几乎都长这样；
    # 而真实 IP 的末段是 0 时基本是网络地址，也很少出现在文档里）
    if ($d -eq 0 -and $c -le 20) { return $true }

    # ---- 特殊保留段 ----
    if ($a -eq 0) { return $true }                              # 0.0.0.0/8
    if ($a -eq 127) { return $true }                            # 回环
    if ($a -eq 10) { return $true }                             # 私网
    if ($a -eq 172 -and $b -ge 16 -and $b -le 31) { return $true }
    if ($a -eq 192 -and $b -eq 168) { return $true }
    if ($a -eq 169 -and $b -eq 254) { return $true }            # link-local
    if ($a -eq 100 -and $b -ge 64 -and $b -le 127) { return $true }  # CGNAT
    if ($a -ge 224) { return $true }                            # 组播/保留
    if ($a -eq 192 -and $b -eq 0 -and $c -eq 0) { return $true }     # 192.0.0.0/24
    if ($a -eq 192 -and $b -eq 0 -and $c -eq 2) { return $true }     # RFC5737 文档段
    if ($a -eq 198 -and $b -eq 51 -and $c -eq 100) { return $true }  # RFC5737
    if ($a -eq 203 -and $b -eq 0 -and $c -eq 113) { return $true }   # RFC5737
    if ($a -eq 255) { return $true }
    if (Test-IsFakeIp $a $b) { return $true }                   # Clash fake-ip

    return $false
}

# ---------------------------------------------------------------------
$found = New-Object System.Collections.ArrayList

function Scan-TextBlob {
    param([string]$blob, [string]$label)

    foreach ($m in [regex]::Matches($blob, '(?:\d{1,3}\.){3}\d{1,3}')) {
        $ip = $m.Value
        if (Test-IsIgnorable $ip) { continue }
        [void]$found.Add([pscustomobject]@{ Ip = $ip; Where = $label })
    }
}

# 支持的文本扩展名
$TEXT_EXT = @('.md', '.txt', '.cs', '.ps1', '.py', '.json', '.yml', '.yaml', '.cmd', '.bat')

if ($Text) {
    Scan-TextBlob -blob $Text -label '(参数)'
}
elseif ($Zip) {
    if (-not (Test-Path $Zip)) {
        Write-Host "  找不到 zip: $Zip" -ForegroundColor Red
        exit 1
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $za = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path $Zip).Path)
    try {
        foreach ($e in $za.Entries) {
            if ($e.Length -gt 3000000) { continue }
            $ext = [IO.Path]::GetExtension($e.FullName).ToLowerInvariant()
            if ($TEXT_EXT -notcontains $ext) { continue }
            $sr = New-Object System.IO.StreamReader($e.Open())
            try {
                $t = $sr.ReadToEnd()
                Scan-TextBlob -blob $t -label $e.FullName
            } finally { $sr.Close() }
        }
    } finally { $za.Dispose() }
}
elseif ($Path) {
    if (-not (Test-Path $Path)) {
        Write-Host "  找不到路径: $Path" -ForegroundColor Red
        exit 1
    }
    $items = if (Test-Path $Path -PathType Leaf) { @(Get-Item $Path) }
             else { Get-ChildItem $Path -Recurse -File }

    $selfPath = $PSCommandPath
    foreach ($f in $items) {
        if ($f.Length -gt 3000000) { continue }
        if ($TEXT_EXT -notcontains $f.Extension.ToLowerInvariant()) { continue }
        # 跳过自己 —— 这个文件的注释里有判断逻辑的示例，不跳过会自匹配
        if ($selfPath -and $f.FullName -eq $selfPath) { continue }
        # dist 里的 exe 不扫（二进制）
        try {
            $t = [IO.File]::ReadAllText($f.FullName)
        } catch { continue }
        Scan-TextBlob -blob $t -label $f.FullName
    }
}
else {
    Write-Host '  用法: leakscan.ps1 -Path <dir|file> | -Zip <zip> | -Text <string>'
    exit 1
}

# ---------------------------------------------------------------------
if ($found.Count -eq 0) {
    Write-Host '  CLEAN' -ForegroundColor Green
    exit 0
}

Write-Host ''
Write-Host "  发现 $($found.Count) 处疑似真实 IP：" -ForegroundColor Red
$byIp = $found | Group-Object Ip | Sort-Object Count -Descending
foreach ($g in $byIp) {
    $where = ($g.Group | Select-Object -First 3 | ForEach-Object { $_.Where }) -join ' ; '
    Write-Host ("    " + $g.Name.PadRight(18) + " x" + $g.Count.ToString().PadRight(3) + "  " + $where) -ForegroundColor Red
}
Write-Host ''
exit 1
