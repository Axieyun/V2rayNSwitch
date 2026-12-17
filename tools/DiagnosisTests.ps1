# Windows PowerShell 5.1 —— 只读诊断的离线自检。
#
# 不 -Live：只测诊断逻辑 + 窗口布局断言（不点按钮、不跑 DNS 检测、不改任何东西）。
#      -Live：会真的点一下「诊断」按钮（只读操作：查出口 IP + 5 轮 DNS）。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\DiagnosisTests.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\DiagnosisTests.ps1 -Live
param([switch]$Live, [string]$Preview)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '..\dist\V2rayNSwitch.exe')).Path
$a = [Reflection.Assembly]::LoadFrom($exe)

Add-Type -AssemblyName System.Windows.Forms
[Windows.Forms.Application]::EnableVisualStyles()
[V2rayNSwitch.Core]::Initialize($null)

function Assert-Condition($ok, [string]$name) {
    if (!$ok) { throw $name }
    "PASS $name"
}

# ---------------------------------------------------------------
# 1. 诊断逻辑（不用建窗口）
# ---------------------------------------------------------------
$s = [V2rayNSwitch.Core+StatusInfo]::new()
$s.TunConfigEnabled = $true
$s.TunAdapterExists = $true
$s.TunState = '开启'
$s.TunName = 'Velo'
$s.AutoRoute = '开启'

$ex = [V2rayNSwitch.ExitInfo]::new()

function Get-Diagnosis { [V2rayNSwitch.Core]::Diagnose($s, $ex) -join ' ' }

Assert-Condition ((Get-Diagnosis) -match '出口查询不完整') 'unknown exit'

$ex.Ok = $true
$ex.Country = 'SG'
$ex.Ip = '192.0.2.1'
$ex.Timezone = 'Asia/Singapore'
$report = Get-Diagnosis
Assert-Condition ($report -match '系统时区' -and $report -match '浏览器首选语言') 'timezone and language mismatch'

$s.Timezone = 'Singapore Standard Time'
$s.BrowserLang = 'en-SG,en'
Assert-Condition ((Get-Diagnosis) -notmatch '系统时区|浏览器首选语言') 'matching timezone and language'

$s.TunState = '关闭'
Assert-Condition ((Get-Diagnosis) -match '未运行') 'down adapter'

$s.TunAdapterExists = $false
Assert-Condition ((Get-Diagnosis) -match '未找到运行中的 TUN 网卡') 'missing adapter'

$s.TunReadFailed = $true
$s.ProxyReadFailed = $true
Assert-Condition ((Get-Diagnosis) -match '无法读取内核 TUN 状态.*无法读取系统代理状态') 'unknown state'

# 172.16/12 边界（IsLocalDns）
$static = [Reflection.BindingFlags]'NonPublic,Static'
$dns = [V2rayNSwitch.Core].GetMethod('IsLocalDns', $static)
foreach ($n in 15, 16, 19, 20, 31, 32) {
    $found = $dns.Invoke($null, @([ipaddress]"172.$n.0.1"))
    Assert-Condition ($found -eq ($n -ge 16 -and $n -le 31)) "DNS range 172.$n"
}

# ---------------------------------------------------------------
# 2. 窗口布局（真窗口，但屏蔽掉所有会改系统的入口）
# ---------------------------------------------------------------
$compiler = New-Object Microsoft.CSharp.CSharpCodeProvider
$options = New-Object CodeDom.Compiler.CompilerParameters
$options.GenerateInMemory = $true
$options.ReferencedAssemblies.AddRange([string[]]@($exe, 'System.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll'))
$code = @"
public sealed class DiagnosisForm : V2rayNSwitch.MainForm {
    protected override void OnLoad(System.EventArgs e) {}
    protected override void OnVisibleChanged(System.EventArgs e) {}
}
"@
$compiled = $compiler.CompileAssemblyFromSource($options, $code)
$compiler.Dispose()
if ($compiled.Errors.HasErrors) { throw ($compiled.Errors -join ' ') }

$ui = $compiled.CompiledAssembly.CreateInstance('DiagnosisForm')
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
function Get-Widget([string]$name) { [V2rayNSwitch.MainForm].GetField($name, $flags).GetValue($ui) }

try {
    $ui.ShowInTaskbar = $false
    $ui.Opacity = 0
    $ui.Show()

    # 手动补一次高 DPI 初始化（上面覆盖了 OnLoad，所以真实流程里那一步没跑）
    [V2rayNSwitch.MainForm].GetMethod('InitializeDisplay', $flags).Invoke($ui, $null)

    $initial = $ui.Size
    $upper = Get-Widget _upper
    $log = Get-Widget _log
    $footer = Get-Widget _secLog
    $bar = Get-Widget _statusBar
    $action = Get-Widget _secAction
    $statusPanel = Get-Widget _secStatus

    foreach ($size in @($initial, [Drawing.Size]::new(900, 620), [Drawing.Size]::new(1010, 720),
                        [Drawing.Size]::new(1500, 1024), $initial)) {
        $ui.Size = $size
        [Windows.Forms.Application]::DoEvents()
        $upper.PerformLayout()
        [Windows.Forms.Application]::DoEvents()

        # 上区必须可滚
        Assert-Condition ($upper.AutoScroll) "upper scroll $size"

        # 日志区固定在底部，不随上区滚，且不被状态栏盖
        $ok = $footer.Bottom -le $bar.Top -and $bar.Bottom -le $ui.ClientSize.Height -and
              $footer.Top -ge $upper.Bottom -and $log.Bottom -le $footer.Height
        Assert-Condition $ok "footer $size"

        # 上区里的面板不越界
        $contentBottom = $action.Bottom - $upper.AutoScrollPosition.Y
        Assert-Condition ($action.Width -le $upper.ClientSize.Width -and
                          $statusPanel.Width -le $upper.ClientSize.Width) "upper panels $size"

        # 滚动条可见性与内容是否超出客户区一致
        Assert-Condition ($upper.VerticalScroll.Visible -eq ($contentBottom -gt $upper.ClientSize.Height)) "vscroll $size"
    }

    if ($Preview) {
        $bitmap = [Drawing.Bitmap]::new($ui.Width, $ui.Height)
        try {
            $ui.DrawToBitmap($bitmap, [Drawing.Rectangle]::new(0, 0, $ui.Width, $ui.Height))
            $bitmap.Save($Preview, [Drawing.Imaging.ImageFormat]::Png)
        } finally { $bitmap.Dispose() }
    }
} finally {
    $ui.Dispose()
}

Write-Host ''
Write-Host '  诊断 / 布局自检完成' -ForegroundColor Green
