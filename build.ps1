# 编译 V2rayNSwitch.exe
#
# 用 Windows 自带的 csc.exe（.NET Framework 4.x 自带），无需安装任何东西。
# 产物：dist\V2rayNSwitch.exe（单文件，可直接分发）

[CmdletBinding()]
param(
  [switch]$DebugBuild,
  [switch]$Run
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path -Parent $PSCommandPath
$src = Join-Path $root 'src\Core.cs'
$outDir = Join-Path $root 'dist'
$exe = Join-Path $outDir 'V2rayNSwitch.exe'

Write-Host ''
Write-Host '==============================================================' -ForegroundColor White
Write-Host '  编译 V2rayNSwitch.exe' -ForegroundColor White
Write-Host '==============================================================' -ForegroundColor White
Write-Host ''

if (-not (Test-Path $src)) {
  Write-Host "  [XX] 找不到源文件: $src" -ForegroundColor Red
  exit 1
}

# 找 csc.exe（.NET Framework 自带）
$cscCandidates = @(
  "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
  "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe",
  "$env:WINDIR\Microsoft.NET\Framework64\v3.5\csc.exe",
  "$env:WINDIR\Microsoft.NET\Framework\v3.5\csc.exe"
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $csc) {
  Write-Host '  [XX] 找不到 csc.exe' -ForegroundColor Red
  Write-Host ''
  Write-Host '  这说明 .NET Framework 4.x 没装（极少见，Win10/11 都自带）。' -ForegroundColor Yellow
  Write-Host '  可以从这里装：https://dotnet.microsoft.com/download/dotnet-framework' -ForegroundColor DarkGray
  exit 1
}

Write-Host "  编译器: $csc" -ForegroundColor DarkGray

# 找 .NET Framework 引用程序集目录
$refDir = $null
foreach ($v in @('v4.8', 'v4.7.2', 'v4.7.1', 'v4.7', 'v4.6.2', 'v4.6.1', 'v4.6', 'v4.5.2', 'v4.5.1', 'v4.5', 'v4.0')) {
  $p = "$env:ProgramFiles (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\$v"
  if (Test-Path $p) { $refDir = $p; break }
}
if ($refDir) {
  Write-Host "  引用程序集: $refDir" -ForegroundColor DarkGray
} else {
  Write-Host '  (没找到引用程序集目录，用运行时程序集)' -ForegroundColor DarkGray
}

if (-not (Test-Path $outDir)) {
  New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

# ---------------------------------------------------------------------------
# 生成图标（首次编译时）
# ---------------------------------------------------------------------------
$iconPath = Join-Path $root 'assets\icon.ico'
if (-not (Test-Path $iconPath)) {
  try {
    $assetsDir = Join-Path $root 'assets'
    if (-not (Test-Path $assetsDir)) { New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null }

    Add-Type -AssemblyName System.Drawing

    # 256x256：渐变圆角底 + 白色对勾
    $bmp = New-Object System.Drawing.Bitmap(256, 256)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $rr = 56
    $path.AddArc(0, 0, $rr, $rr, 180, 90)
    $path.AddArc(256 - $rr, 0, $rr, $rr, 270, 90)
    $path.AddArc(256 - $rr, 256 - $rr, $rr, $rr, 0, 90)
    $path.AddArc(0, 256 - $rr, $rr, $rr, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
      (New-Object System.Drawing.Point(0, 0)),
      (New-Object System.Drawing.Point(256, 256)),
      [System.Drawing.Color]::FromArgb(52, 138, 86),
      [System.Drawing.Color]::FromArgb(26, 88, 148))
    $g.FillPath($brush, $path)

    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 28)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $pts = @(
      (New-Object System.Drawing.Point(66, 132)),
      (New-Object System.Drawing.Point(112, 178)),
      (New-Object System.Drawing.Point(192, 82))
    )
    $g.DrawLines($pen, $pts)

    $pen.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()

    # 单张 256x256 PNG-in-ICO
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $png = $ms.ToArray()
    $ms.Dispose()
    $bmp.Dispose()

    $fs = [System.IO.File]::Create($iconPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0)          # reserved
    $bw.Write([UInt16]1)          # type = icon
    $bw.Write([UInt16]1)          # count
    $bw.Write([Byte]0)            # width  (0 = 256)
    $bw.Write([Byte]0)            # height (0 = 256)
    $bw.Write([Byte]0)            # color count
    $bw.Write([Byte]0)            # reserved
    $bw.Write([UInt16]1)          # planes
    $bw.Write([UInt16]32)         # bit count
    $bw.Write([UInt32]$png.Length)
    $bw.Write([UInt32]22)         # data offset
    $bw.Write($png)
    $bw.Flush(); $bw.Dispose(); $fs.Dispose()

    Write-Host ("  图标已生成  " + [math]::Round((Get-Item $iconPath).Length / 1KB, 1) + " KB") -ForegroundColor DarkGray
  } catch {
    Write-Host ("  (图标生成失败，用默认图标: " + $_.Exception.Message + ")") -ForegroundColor DarkGray
    $iconPath = $null
  }
} else {
  Write-Host '  图标: 已有' -ForegroundColor DarkGray
}

# ---------------------------------------------------------------------------
# 程序集版本信息
# ---------------------------------------------------------------------------
$ver = '1.0.12.0'
$asmInfo = Join-Path $env:TEMP ('v2raynswitch-asm-' + [guid]::NewGuid().ToString('N') + '.cs')

try {
@"
using System.Reflection;
using System.Runtime.InteropServices;
[assembly: AssemblyTitle("V2rayN 一键切换")]
[assembly: AssemblyDescription("Clash DNS 防泄露 + 时区/语言自动对齐")]
[assembly: AssemblyProduct("V2rayNSwitch")]
[assembly: AssemblyCopyright("MIT License")]
[assembly: AssemblyVersion("$ver")]
[assembly: AssemblyFileVersion("$ver")]
[assembly: ComVisible(false)]
"@ | Set-Content $asmInfo -Encoding UTF8

# 组装参数
$cscArgs = @(
  '/nologo',
  '/target:winexe',
  '/platform:anycpu',
  '/optimize+',
  '/codepage:65001'
)

if (-not $DebugBuild) {
  $cscArgs += '/debug-'
  $cscArgs += '/define:RELEASE'
} else {
  $cscArgs += '/debug+'
  $cscArgs += '/define:DEBUG'
}

# 引用
$refs = @('System.dll', 'System.Core.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll',
          'System.Web.Extensions.dll', 'System.Net.Http.dll')
foreach ($r in $refs) {
  $cscArgs += "/r:$r"
}

# 图标
if ($iconPath -and (Test-Path $iconPath)) {
  $cscArgs += ('/win32icon:' + $iconPath)
}

# 程序集信息 + 源码（多文件）
$cscArgs += '/out:' + $exe
$cscArgs += $asmInfo
$srcDir = Join-Path $root 'src'
# 高 DPI：声明 PerMonitorV2 感知（否则 Windows 会把窗口位图拉伸，模糊）
$manifest = Join-Path $srcDir 'V2rayNSwitch.manifest'
if (Test-Path $manifest) {
  $cscArgs += ('/win32manifest:' + $manifest)
}
Get-ChildItem $srcDir -Filter '*.cs' | Sort-Object Name | ForEach-Object {
  $cscArgs += $_.FullName
}

Write-Host ''
Write-Host '  编译中…' -ForegroundColor Cyan
Write-Host ''

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$output = & $csc $cscArgs 2>&1
$sw.Stop()
$exitCode = $LASTEXITCODE

$output | ForEach-Object { "  " + $_ }

Write-Host ''
if ($exitCode -ne 0) {
  Write-Host '  [XX] 编译失败' -ForegroundColor Red
  exit $exitCode
}

if (-not (Test-Path $exe)) {
  Write-Host '  [XX] 编译成功但找不到产物' -ForegroundColor Red
  exit 1
}

$info = Get-Item $exe
Write-Host ('  [OK] 编译成功  ' + [math]::Round($info.Length / 1KB, 1) + ' KB  ' + $sw.ElapsedMilliseconds + ' ms') -ForegroundColor Green
Write-Host ('       输出: ' + $exe) -ForegroundColor DarkGray
}
finally {
  # 无论编译成败都清理临时程序集信息文件（原来只在成功分支删 → 编译失败会泄漏到 %TEMP%）
  if (Test-Path $asmInfo) { Remove-Item $asmInfo -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
Write-Host '==============================================================' -ForegroundColor White
Write-Host '  完成' -ForegroundColor Green
Write-Host '==============================================================' -ForegroundColor White
Write-Host ''
Write-Host '  运行: 双击 dist\V2rayNSwitch.exe' -ForegroundColor DarkGray
Write-Host '  提权: 右键 → 以管理员身份运行' -ForegroundColor DarkGray
Write-Host ''

if ($Run) {
  Write-Host '  正在启动…' -ForegroundColor Cyan
  Start-Process $exe
}


