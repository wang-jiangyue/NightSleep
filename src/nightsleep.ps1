<#
    NightSleep - minimal nightly lockdown for Windows 10/11 (Home included).
    Modes: install | uninstall | lock | supervise | restore | status

    This file MUST stay UTF-8 with BOM: the UI strings below are Chinese.
#>
[CmdletBinding()]
param(
    [ValidateSet('lock', 'supervise', 'restore', 'status', 'install', 'uninstall')]
    [string]$Mode = 'supervise',

    # testing only: lock right now for N minutes regardless of the window
    [int]$ForceMinutes = 0
)

# ============================== 设置 ==============================
# 强制版（v2.0.0）：锁屏时段只在这里写死。程序界面不提供任何修改入口，
# 要改时段只能由 AI 改这个文件、重新编译安装包并重新安装。
# 结束时间早于开始时间表示跨午夜。
$Windows = @(
    @{ Start = '13:00'; End = '14:00' }
    @{ Start = '22:00'; End = '06:00' }
)
$PatrolMinutes = 5         # 巡查间隔（分钟），用于被杀/重启后自愈
$MaxLockHours  = 10        # 单次锁屏最长时长，防时间写错把自己锁死
# ==================================================================

$ErrorActionPreference = 'Stop'

$InstallDir = Join-Path $env:ProgramData 'NightSleep'
$SelfPath   = $MyInvocation.MyCommand.Path
$RuntimeDir = if (Test-Path -LiteralPath (Join-Path $InstallDir 'nightsleep.ps1')) { $InstallDir } else { Split-Path -Parent $SelfPath }
$script:RuntimeDir = $RuntimeDir
$GuardPath  = Join-Path $RuntimeDir 'nightsleep.ps1'
$Launcher   = Join-Path $RuntimeDir 'hidden-launch.vbs'
$LogDir     = Join-Path $RuntimeDir 'logs'
$LogPath    = Join-Path $LogDir 'guard.log'
$PidFile    = Join-Path $RuntimeDir 'lock.pid'
$PolicyFile = Join-Path $RuntimeDir 'policy.json'

$TaskStart  = 'NightSleep_Start'
$TaskStop   = 'NightSleep_Stop'
$TaskPatrol = 'NightSleep_Patrol'

$PolicyKey  = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\System'
$PolicyName = 'DisableTaskMgr'

$script:AllowClose       = $false
$script:ShutdownRequested = $false

function Write-Log {
    param([string]$Message)
    try {
        if (-not (Test-Path -LiteralPath $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
        $line = '{0} [{1}] {2} {3}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $PID, $Mode, $Message
        Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
        $all = @(Get-Content -LiteralPath $LogPath -Encoding UTF8 -ErrorAction SilentlyContinue)
        if ($all.Count -ge 300) { Set-Content -LiteralPath $LogPath -Value $all[($all.Count - 150)..($all.Count - 1)] -Encoding UTF8 }
    }
    catch { }
}

function Get-OneWindowState {
    param([datetime]$Now, [string]$Start, [string]$End)
    $s = [datetime]::ParseExact($Start, 'HH:mm', $null)
    $e = [datetime]::ParseExact($End, 'HH:mm', $null)
    $startToday = $Now.Date.Add($s.TimeOfDay)
    $endToday   = $Now.Date.Add($e.TimeOfDay)
    if ($s -lt $e) {
        if ($Now -ge $startToday -and $Now -lt $endToday) {
            return [pscustomobject]@{ InWindow = $true; EndAt = $endToday }
        }
    }
    else {
        if ($Now -lt $endToday) { return [pscustomobject]@{ InWindow = $true; EndAt = $endToday } }
        if ($Now -ge $startToday) { return [pscustomobject]@{ InWindow = $true; EndAt = $endToday.AddDays(1) } }
    }
    return [pscustomobject]@{ InWindow = $false; EndAt = $null }
}

function Get-NextStart {
    param([datetime]$Now)
    $best = $null
    foreach ($w in $Windows) {
        $s = [datetime]::ParseExact($w.Start, 'HH:mm', $null)
        $t = $Now.Date.Add($s.TimeOfDay)
        if ($t -le $Now) { $t = $t.AddDays(1) }
        if ($null -eq $best -or $t -lt $best) { $best = $t }
    }
    return $best
}

function Get-WindowSummary {
    $parts = @()
    foreach ($w in $Windows) {
        $tail = ''
        if ([datetime]::ParseExact($w.End, 'HH:mm', $null) -le [datetime]::ParseExact($w.Start, 'HH:mm', $null)) { $tail = '次日' }
        $parts += ($w.Start + ' - ' + $tail + $w.End)
    }
    return ($parts -join '，')
}

function Get-WindowState {
    $now = Get-Date

    if ($ForceMinutes -gt 0) {
        $end = $now.AddMinutes($ForceMinutes)
        $cap = $now.AddHours($MaxLockHours)
        if ($end -gt $cap) { $end = $cap }
        return [pscustomobject]@{ InWindow = $true; EndAt = $end; Now = $now }
    }

    $endAt = $null
    foreach ($w in $Windows) {
        $r = Get-OneWindowState -Now $now -Start $w.Start -End $w.End
        if ($r.InWindow -and ($null -eq $endAt -or $r.EndAt -lt $endAt)) { $endAt = $r.EndAt }
    }
    if ($null -eq $endAt) { return [pscustomobject]@{ InWindow = $false; EndAt = $null; Now = $now } }

    $cap = $now.AddHours($MaxLockHours)
    if ($endAt -gt $cap) { $endAt = $cap }
    if ($endAt -le $now) { $endAt = $now.AddMinutes(1) }

    return [pscustomobject]@{ InWindow = $true; EndAt = $endAt; Now = $now }
}

# ------------------------------------------------------------ registry ---

function Save-PolicyState {
    if (Test-Path -LiteralPath $PolicyFile) { return }
    $had = $false
    $val = $null
    if (Test-Path $PolicyKey) {
        $item = Get-ItemProperty -Path $PolicyKey -Name $PolicyName -ErrorAction SilentlyContinue
        if ($item -and ($item.PSObject.Properties.Name -contains $PolicyName)) {
            $had = $true
            $val = [int]$item.$PolicyName
        }
    }
    (@{ Had = $had; Value = $val } | ConvertTo-Json) | Set-Content -LiteralPath $PolicyFile -Encoding UTF8
}

function Enable-LockPolicy {
    if (-not (Test-Path $PolicyKey)) { New-Item -Path $PolicyKey -Force | Out-Null }
    Set-ItemProperty -Path $PolicyKey -Name $PolicyName -Value 1 -Type DWord
}

function Restore-LockPolicy {
    if (Test-Path -LiteralPath $PolicyFile) {
        try {
            $saved = Get-Content -LiteralPath $PolicyFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($saved.Had) { Set-ItemProperty -Path $PolicyKey -Name $PolicyName -Value ([int]$saved.Value) -Type DWord }
            else { Remove-ItemProperty -Path $PolicyKey -Name $PolicyName -ErrorAction SilentlyContinue }
        }
        catch { Write-Log ('policy restore failed: ' + $_.Exception.Message) }
        Remove-Item -LiteralPath $PolicyFile -Force -ErrorAction SilentlyContinue
        Write-Log 'lock policy restored'
        return
    }
    Remove-ItemProperty -Path $PolicyKey -Name $PolicyName -ErrorAction SilentlyContinue
}

# ----------------------------------------------------------- processes ---

function Test-LockRunning {
    if (-not (Test-Path -LiteralPath $PidFile)) { return $false }
    try { $raw = (Get-Content -LiteralPath $PidFile -Raw).Trim() } catch { return $false }
    $id = 0
    if (-not [int]::TryParse($raw, [ref]$id)) { return $false }
    if ($id -eq $PID) { return $false }
    $p = Get-Process -Id $id -ErrorAction SilentlyContinue
    return [bool]$p
}

function Stop-LockAndRestore {
    $killed = $false
    if (Test-Path -LiteralPath $PidFile) {
        try { $raw = (Get-Content -LiteralPath $PidFile -Raw).Trim() } catch { $raw = '' }
        $id = 0
        if ([int]::TryParse($raw, [ref]$id) -and $id -ne $PID) {
            $p = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($p -and $p.ProcessName -match '^(powershell|pwsh)$') {
                try { Stop-Process -Id $id -Force -ErrorAction Stop; $killed = $true } catch { }
            }
        }
        Remove-Item -LiteralPath $PidFile -Force -ErrorAction SilentlyContinue
    }
    Restore-LockPolicy
    Write-Log ('restore done, killed=' + $killed)
}

function Start-LockProcess {
    if (Test-Path -LiteralPath $Launcher) {
        $wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'
        $arg = '"' + $Launcher + '" "' + $GuardPath + '" -Mode lock'
        Start-Process -FilePath $wscript -ArgumentList $arg -WindowStyle Hidden
    }
    else {
        Start-Process -FilePath 'powershell.exe' -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden',
            '-File', ('"' + $GuardPath + '"'), '-Mode', 'lock'
        ) -WindowStyle Hidden
    }
    Write-Log 'lock process started'
}

# --------------------------------------------------------- lock screen ---

$KeyHookSource = @'
using System;
using System.Runtime.InteropServices;

public class NightSleepKeys
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_TAB = 0x09;
    private const int VK_F4 = 0x73;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private static LowLevelKeyboardProc _proc = HookCallback;
    private static IntPtr _hook = IntPtr.Zero;

    public static bool Active = false;

    public static void Start()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
    }

    public static void Stop()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            bool down = (wParam == (IntPtr)WM_KEYDOWN) || (wParam == (IntPtr)WM_SYSKEYDOWN);
            if (nCode >= 0 && Active && down)
            {
                int vk = Marshal.ReadInt32(lParam);
                bool alt = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                bool win = ((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0) || ((GetAsyncKeyState(VK_RWIN) & 0x8000) != 0);

                if (vk == VK_LWIN || vk == VK_RWIN) return (IntPtr)1;      // both Windows keys
                if (vk == VK_TAB && (alt || win)) return (IntPtr)1;        // Alt+Tab / Win+Tab
                if (vk == VK_F4 && alt) return (IntPtr)1;                  // Alt+F4
            }
        }
        catch { }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
'@

function Format-Remaining {
    param([double]$Minutes)
    $m = [int][math]::Ceiling($Minutes)
    if ($m -lt 0) { $m = 0 }
    if ($m -ge 60) { return ('{0} 小时 {1} 分钟' -f [int]($m / 60), ($m % 60)) }
    return ('{0} 分钟' -f $m)
}

function Show-LockScreen {
    param($State)

    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing

    $hookOk = $false
    try {
        Add-Type -TypeDefinition $KeyHookSource -ErrorAction Stop
        [NightSleepKeys]::Start()
        [NightSleepKeys]::Active = $true
        $hookOk = $true
        Write-Log 'keyboard filter installed'
    }
    catch { Write-Log ('keyboard filter failed, continuing without it: ' + $_.Exception.Message) }

    $form = New-Object System.Windows.Forms.Form
    $form.FormBorderStyle = 'None'
    $form.StartPosition   = 'Manual'
    $form.ShowInTaskbar   = $false
    $form.TopMost         = $true
    $form.BackColor       = [System.Drawing.Color]::Black
    $form.Text            = 'NightSleep'
    $form.KeyPreview      = $true

    $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $form.Bounds = New-Object System.Drawing.Rectangle($b.X, $b.Y, $b.Width, $b.Height)

    $label = New-Object System.Windows.Forms.Label
    $label.Dock      = 'Fill'
    $label.TextAlign = 'MiddleCenter'
    $label.ForeColor = [System.Drawing.Color]::FromArgb(255, 150, 160, 180)
    $label.Font      = New-Object System.Drawing.Font('Microsoft YaHei', 26)
    $label.Text      = ''
    $form.Controls.Add($label)

    $btn = New-Object System.Windows.Forms.Button
    $btn.Text      = '关 机'
    $btn.FlatStyle = 'Flat'
    $btn.Size      = New-Object System.Drawing.Size(150, 46)
    $btn.Font      = New-Object System.Drawing.Font('Microsoft YaHei', 12)
    $btn.BackColor = [System.Drawing.Color]::FromArgb(255, 22, 28, 44)
    $btn.ForeColor = [System.Drawing.Color]::FromArgb(255, 225, 232, 245)
    $btn.FlatAppearance.BorderColor = [System.Drawing.Color]::FromArgb(255, 88, 102, 132)
    $btn.Location  = New-Object System.Drawing.Point(($form.ClientSize.Width - 170), ($form.ClientSize.Height - 66))
    $btn.TabStop   = $false
    $form.Controls.Add($btn)
    $btn.BringToFront()
    $form.ActiveControl = $null

    $btn.Add_Click({
        $script:ShutdownRequested = $true
        $script:AllowClose = $true
        $form.Close()
    })

    $form.Add_FormClosing({
        param($sender, $e)
        $systemClose = ($e.CloseReason -eq [System.Windows.Forms.CloseReason]::WindowsShutDown) -or
                       ($e.CloseReason -eq [System.Windows.Forms.CloseReason]::TaskManagerClosing) -or
                       ($e.CloseReason -eq [System.Windows.Forms.CloseReason]::ApplicationExitCall)
        if (-not $systemClose -and -not $script:AllowClose) { $e.Cancel = $true }
    })

    $endAt = $State.EndAt
    $endLabel = $endAt.ToString('HH:mm')
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 1000
    $timer.Add_Tick({
        $now = Get-Date
        if ($now -ge $endAt) {
            $script:AllowClose = $true
            $form.Close()
            return
        }
        $left = ($endAt - $now).TotalMinutes
        $label.Text = ('现在该休息了。' + "`n" + $endLabel + ' 自动解除 · 还有 ' + (Format-Remaining -Minutes $left))
        if (-not $form.TopMost) { $form.TopMost = $true }
    })

    $timer.Start()

    $label.Text = ('现在该休息了。' + "`n" + $endLabel + ' 自动解除 · 还有 ' + (Format-Remaining -Minutes (($endAt - (Get-Date)).TotalMinutes)))

    Write-Log ('lock screen shown, until ' + $endAt.ToString('yyyy-MM-dd HH:mm:ss'))
    [System.Windows.Forms.Application]::Run($form)

    $timer.Stop()
    $timer.Dispose()
    if ($hookOk) { try { [NightSleepKeys]::Stop() } catch { } }
    $form.Dispose()
    Write-Log 'lock screen closed'
}

# -------------------------------------------------------------- install ---

function Use-InstallPaths {
    $script:RuntimeDir = $InstallDir
    $script:GuardPath  = Join-Path $InstallDir 'nightsleep.ps1'
    $script:Launcher   = Join-Path $InstallDir 'hidden-launch.vbs'
    $script:LogDir     = Join-Path $InstallDir 'logs'
    $script:LogPath    = Join-Path $script:LogDir 'guard.log'
    $script:PidFile    = Join-Path $InstallDir 'lock.pid'
    $script:PolicyFile = Join-Path $InstallDir 'policy.json'
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Write-Launcher {
    $vbs = @'
Set sh = CreateObject("WScript.Shell")
q = Chr(34)
cmd = q & sh.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe" & q & " -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File " & q & WScript.Arguments(0) & q
For i = 1 To WScript.Arguments.Count - 1
  cmd = cmd & " " & WScript.Arguments(i)
Next
sh.Run cmd, 0, False
'@
    Set-Content -LiteralPath $Launcher -Value $vbs -Encoding ASCII
}

function Register-Tasks {
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                    -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
    $wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'

    $makeAction = {
        param([string]$extra)
        New-ScheduledTaskAction -Execute $wscript -Argument ('"' + $Launcher + '" "' + $GuardPath + '"' + $extra)
    }

    $i = 1
    foreach ($w in $Windows) {
        Register-ScheduledTask -TaskName ($TaskStart + $i) -Action (& $makeAction ' -Mode lock') `
            -Trigger (New-ScheduledTaskTrigger -Daily -At $w.Start) `
            -Settings $settings -Principal $principal -Force | Out-Null

        Register-ScheduledTask -TaskName ($TaskStop + $i) -Action (& $makeAction ' -Mode restore') `
            -Trigger (New-ScheduledTaskTrigger -Daily -At $w.End) `
            -Settings $settings -Principal $principal -Force | Out-Null
        $i++
    }

    $triggers = @()
    $triggers += (New-ScheduledTaskTrigger -AtLogOn -User $user)
    $triggers += (New-ScheduledTaskTrigger -Once -At ((Get-Date).Date) `
                    -RepetitionInterval (New-TimeSpan -Minutes $PatrolMinutes))

    Register-ScheduledTask -TaskName $TaskPatrol -Action (& $makeAction ' -Mode supervise') `
        -Trigger $triggers -Settings $settings -Principal $principal -Force | Out-Null

    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    if (-not (Test-Path $runKey)) { New-Item -Path $runKey -Force | Out-Null }
    Set-ItemProperty -Path $runKey -Name 'NightSleep' `
        -Value ('"' + $wscript + '" "' + $Launcher + '" "' + $GuardPath + '" -Mode supervise') -Type String

    Write-Log 'tasks registered'
}

function Unregister-Tasks {
    Get-ScheduledTask -TaskName 'NightSleep_*' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction Stop } catch { }
    }
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'NightSleep' -ErrorAction SilentlyContinue
}

function Install-NightSleep {
    if (-not (Test-Admin)) {
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @(
            '-NoExit', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $SelfPath + '"'), '-Mode', 'install'
        )
        exit 0
    }

    Use-InstallPaths

    if (-not (Test-Path -LiteralPath $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
    if ($SelfPath -ne $GuardPath) { Copy-Item -LiteralPath $SelfPath -Destination $GuardPath -Force }
    Write-Launcher

    Stop-LockAndRestore
    Unregister-Tasks
    Register-Tasks

    $w = Get-WindowState
    if ($w.InWindow) {
        Write-Host ('注意：当前时间已在锁屏时段内，' + $PatrolMinutes + ' 分钟内会自动锁屏。')
    }
    Write-Host '已安装并启用。'
    Write-Host ('锁屏时段：' + (Get-WindowSummary))
    Write-Host ('安装位置：' + $InstallDir)
}

function Uninstall-NightSleep {
    if (-not (Test-Admin)) {
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @(
            '-NoExit', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $SelfPath + '"'), '-Mode', 'uninstall'
        )
        exit 0
    }
    Use-InstallPaths
    Stop-LockAndRestore
    Unregister-Tasks
    Write-Host '已停止并解除：计划任务与开机启动项已删除。'
    Write-Host ('文件仍在：' + $InstallDir + '（可手动删除）')
}

# ----------------------------------------------------------------- main ---

switch ($Mode) {
    'status' {
        $w = Get-WindowState
        Write-Output ('现在        : ' + $w.Now.ToString('yyyy-MM-dd HH:mm:ss'))
        Write-Output ('锁屏时段    : ' + (Get-WindowSummary))
        Write-Output ('当前在时段内: ' + $w.InWindow)
        if ($w.InWindow) {
            Write-Output ('解除时间    : ' + $w.EndAt.ToString('yyyy-MM-dd HH:mm:ss'))
        }
        else {
            Write-Output ('下次锁屏    : ' + (Get-NextStart -Now $w.Now).ToString('yyyy-MM-dd HH:mm:ss'))
        }
        Write-Output ('锁屏进程    : ' + (Test-LockRunning))
        Write-Output ('策略文件    : ' + (Test-Path -LiteralPath $PolicyFile))
        Write-Output ('安装位置    : ' + $RuntimeDir)
    }

    'lock' {
        $w = Get-WindowState
        if (-not $w.InWindow) { Write-Log 'not inside the window, refusing to lock'; exit 0 }
        if (Test-LockRunning) { Write-Log 'another lock screen is already running'; exit 0 }

        Set-Content -LiteralPath $PidFile -Value $PID -Encoding ASCII
        try { Save-PolicyState; Enable-LockPolicy } catch { Write-Log ('policy failed: ' + $_.Exception.Message) }

        try { Show-LockScreen -State $w }
        catch { Write-Log ('lock screen error: ' + $_.Exception.Message) }

        Restore-LockPolicy
        Remove-Item -LiteralPath $PidFile -Force -ErrorAction SilentlyContinue

        if ($script:ShutdownRequested) {
            Write-Log 'shutdown requested from lock screen'
            Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\shutdown.exe') `
                -ArgumentList @('/s', '/t', '0') -WindowStyle Hidden
        }
        Write-Log 'lock mode finished'
    }

    'restore' { Stop-LockAndRestore }

    'supervise' {
        $w = Get-WindowState
        $running = Test-LockRunning
        if ($w.InWindow) {
            if (-not $running) { Start-LockProcess }
            else { Write-Log 'inside window, lock already running' }
        }
        else {
            if ($running) { Stop-LockAndRestore }
            else { Restore-LockPolicy }
        }
    }

    'install'   { Install-NightSleep }
    'uninstall' { Uninstall-NightSleep }
}
