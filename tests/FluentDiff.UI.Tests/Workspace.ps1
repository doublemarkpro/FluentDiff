#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Workspace.ps1 -Exe <path-to-FluentDiff.exe>
UI Automation for custom rules, saved sessions and sync preview scope. Local fixture only.
Do not supply paths to your own documents. No simulated keystrokes or desktop-wide queries.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [switch] $HelpersOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('workspace-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffWorkspaceSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffWorkspaceSmoke
{
    public static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr mode);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

        public static bool IsOwner(IntPtr hwnd, int processId)
        {
            uint pid;
            return hwnd != IntPtr.Zero && GetWindowThreadProcessId(hwnd, out pid) != 0 && pid == processId;
        }

        // A WinUI flyout may have its own HWND. Limit enumeration to the
        // threads of this particular test instance and verify the owning PID.
        private delegate bool Visitor(IntPtr hwnd, IntPtr cookie);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, Visitor visitor, IntPtr cookie);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);

        public static IntPtr[] OtherWindows(IntPtr main, int pid, uint[] threads)
        {
            var handles = new System.Collections.Generic.List<IntPtr>();
            foreach (var thread in threads)
                EnumThreadWindows(thread, delegate(IntPtr h, IntPtr cookie) {
                    if (h != main && IsOwner(h, pid) && IsWindowVisible(h)) handles.Add(h);
                    return true;
                }, IntPtr.Zero);
            return handles.ToArray();
        }

        public static void Capture(IntPtr hwnd, int processId, string path)
        {
            if (!IsOwner(hwnd, processId)) throw new InvalidOperationException("The sample window is no longer available.");
            IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                Rect r;
                if (!GetWindowRect(hwnd, out r)) throw new Win32Exception(Marshal.GetLastWin32Error());
                using (var image = new Bitmap(r.Right - r.Left, r.Bottom - r.Top, PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(image))
                    {
                        IntPtr dc = g.GetHdc();
                        try
                        {
                            // PW_RENDERFULLCONTENT. Never fall back to a desktop capture.
                            if (!IsOwner(hwnd, processId) || !PrintWindow(hwnd, dc, 2))
                                throw new InvalidOperationException("PrintWindow failed for the sample window.");
                        }
                        finally { g.ReleaseHdc(dc); }
                    }
                    image.Save(path, ImageFormat.Png);
                }
            }
            finally { if (old != IntPtr.Zero) SetThreadDpiAwarenessContext(old); }
        }
    }
}
'@
}

function Get-FluentDiffWindow {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "FluentDiff exited during startup ($($app.ExitCode))." }
        $handle = $app.MainWindowHandle
        if ([FluentDiffWorkspaceSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffWorkspaceWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The workspace app closed before capture $Name." }
    [FluentDiffWorkspaceSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffWorkspaceControl {
    param([string] $Name, [string] $StatusPattern, [switch] $Dialog, [switch] $Edit, [switch] $Checkbox)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    if ($StatusPattern) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Status')
    } else {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    do {
        if ($app.HasExited -or -not [FluentDiffWorkspaceSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched window closed while waiting for $Name $StatusPattern."
        }
        try {
            $handles = @($window)
            if ($Dialog) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffWorkspaceSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffWorkspaceSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
                $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
                foreach ($item in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
                    $info = $item.Current
                    if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                    if ($StatusPattern) {
                        $last = $info.Name
                        if ($last -match $StatusPattern) { return $item }
                        continue
                    }
                    if (!$info.IsEnabled) { continue }
                    $action = $null
                    $pattern = if ($Edit) { [Windows.Automation.ValuePattern]::Pattern }
                        elseif ($Checkbox) { [Windows.Automation.TogglePattern]::Pattern }
                        else { [Windows.Automation.InvokePattern]::Pattern }
                    if ($item.TryGetCurrentPattern($pattern, [ref]$action)) { return $item }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    Save-FluentDiffWorkspaceWindow 'timeout'
    throw "Timeout for $Name $StatusPattern. Last text: $last"
}

function Invoke-FluentDiffWorkspaceAction {
    param([string] $Name, [switch] $Dialog)
    if ($Name -in '执行同步','确认执行') { throw 'This test must not execute a sync.' }
    $element = Wait-FluentDiffWorkspaceControl -Name $Name -Dialog:$Dialog
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "Invoked $Name"
    if ($Dialog) { Start-Sleep -Milliseconds 400 }
}

function Wait-FluentDiffWorkspaceStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffWorkspaceControl -StatusPattern $Pattern
    Write-Host $status.Current.Name
}

$homeDir = Join-Path $runDir 'state'
$syncDir = Join-Path $runDir 'sync-state'
[void][IO.Directory]::CreateDirectory($homeDir)
[void][IO.Directory]::CreateDirectory($syncDir)
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$left = Join-Path $runDir '上版 A.txt'
$right = Join-Path $runDir '新版 B.txt'
[IO.File]::WriteAllText($left, 'HELLO', $utf8)
[IO.File]::WriteAllText($right, 'hello', $utf8)
$rule = '测试规则 · 忽略大小写'
$session = '大小写比较 01'
$equal = '按当前规则文本一致'

function Start-FluentDiffWorkspace {
    param([string] $First, [string] $Second)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $file.FullName
    $start.WorkingDirectory = $file.DirectoryName
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
    $start.EnvironmentVariables['FLUENTDIFF_WORKSPACE_HOME'] = $homeDir
    $start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = $syncDir
    if ($First) { $start.Arguments = '"{0}" "{1}"' -f $First, $Second }
    return [Diagnostics.Process]::Start($start)
}

function Stop-FluentDiffWorkspace {
    try {
        if (!$app.HasExited) {
            [void]$app.CloseMainWindow()
            if (!$app.WaitForExit(6000)) {
                $app.Kill()
                [void]$app.WaitForExit(3000)
                throw 'Test instance did not close normally.'
            }
        }
        if ($app.ExitCode -ne 0) { throw "Test instance exited with code $($app.ExitCode)." }
    }
    finally { $app.Dispose() }
}

function Set-FluentDiffField {
    param([string] $Field, [string] $Value)
    $element = Wait-FluentDiffWorkspaceControl -Name $Field -Edit -Dialog
    $input = $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $input.SetValue($Value)
    if ($input.Current.Value -cne $Value) { throw "Value not set for $Field." }
}

function Get-FluentDiffField {
    param([string] $Field)
    $element = Wait-FluentDiffWorkspaceControl -Name $Field -Edit
    return $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
}

function Assert-FluentDiffLibrary {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $items = @(Get-ChildItem -LiteralPath $homeDir -Filter 'workspace.json' -File -Recurse -Force)
        if ($items.Count -eq 1) {
            $json = [IO.File]::ReadAllText($items[0].FullName, $utf8)
            $state = $json | ConvertFrom-Json
            if ($state.Sessions.Count -eq 1 -and $state.Rules.Count -eq 1) {
                $saved = $state.Sessions[0]
                if ($saved.Name -cne $session -or $saved.Tabs.Count -ne 1 -or $saved.Active -ne 0 -or
                    $state.Rules[0].Name -cne $rule -or !$state.Rules[0].IgnoreCase -or
                    $saved.Tabs[0].Rules.Name -cne $rule -or !$saved.Tabs[0].Rules.IgnoreCase -or
                    $saved.Tabs[0].Left -ine $left -or $saved.Tabs[0].Right -ine $right) {
                    throw 'The saved session is missing its rule, paths or active tab.'
                }
                if ($json -match '"hello"') { throw 'Source contents unexpectedly persisted in the workspace.' }
                return
            }
        }
        Start-Sleep -Milliseconds 140
    } while ($timer.Elapsed.TotalSeconds -lt 10)
    Save-FluentDiffWorkspaceWindow 'library-timeout'
    throw 'Expected one named rule and one saved session in the isolated workspace.'
}

Write-Host "Workspace fixtures and captures: $runDir"
if ($HelpersOnly) { return }
$app = Start-FluentDiffWorkspace $left $right
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '1\s+个差异块'
    Invoke-FluentDiffWorkspaceAction '比较规则'
    $caseBox = Wait-FluentDiffWorkspaceControl -Name '忽略大小写' -Checkbox -Dialog
    $toggle = $caseBox.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::Off) { throw 'The initial case rule should be off.' }
    $toggle.Toggle()
    Set-FluentDiffField '规则名称' $rule
    if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw 'Ignore-case checkbox did not turn on.' }
    Save-FluentDiffWorkspaceWindow '50-rules'
    Invoke-FluentDiffWorkspaceAction '保存并应用' -Dialog
    Wait-FluentDiffWorkspaceStatus $equal
    Invoke-FluentDiffWorkspaceAction '比较会话'
    Invoke-FluentDiffWorkspaceAction '保存会话' -Dialog
    Set-FluentDiffField '会话名称' $session
    Save-FluentDiffWorkspaceWindow '51-session-name'
    Invoke-FluentDiffWorkspaceAction '确认保存' -Dialog
    Assert-FluentDiffLibrary
    Write-Host 'PASS saved custom rule, comparison state and session paths'
}
finally { Stop-FluentDiffWorkspace }

# Start a new process with no paths and restore the named session.
$app = Start-FluentDiffWorkspace
try {
    $window = Get-FluentDiffWindow
    Invoke-FluentDiffWorkspaceAction '比较会话'
    [void](Wait-FluentDiffWorkspaceControl -Name '恢复会话' -Dialog)
    Save-FluentDiffWorkspaceWindow '52-session-library'
    Invoke-FluentDiffWorkspaceAction '恢复会话' -Dialog
    Wait-FluentDiffWorkspaceStatus $equal
    if ((Get-FluentDiffField '左侧路径') -ine $left -or (Get-FluentDiffField '右侧路径') -ine $right) {
        throw 'Restored paths do not match the saved comparison.'
    }
    if ([IO.File]::ReadAllText($left, $utf8) -cne 'HELLO' -or [IO.File]::ReadAllText($right, $utf8) -cne 'hello') {
        throw 'Restoring a rule modified a source file.'
    }
    Assert-FluentDiffLibrary
    Save-FluentDiffWorkspaceWindow '53-session-restored'
    Write-Host 'PASS restored both paths and ignored case after a fresh launch'
}
finally { Stop-FluentDiffWorkspace }

# Two one-sided files survive the rules. The Markdown file fails inclusion
# and skip.c is explicitly excluded despite matching *.c.
$first = Join-Path $runDir 'Folder A'
$second = Join-Path $runDir 'Folder B'
foreach ($dir in $first, $second) { [void][IO.Directory]::CreateDirectory((Join-Path $dir 'src')) }
[IO.File]::WriteAllText((Join-Path $first 'src\main.c'), 'int main(void) {}', $utf8)
[IO.File]::WriteAllText((Join-Path $second 'api.h'), '#pragma once', $utf8)
[IO.File]::WriteAllText((Join-Path $first 'skip.c'), 'skip', $utf8)
[IO.File]::WriteAllText((Join-Path $second 'notes.md'), '# notes', $utf8)
$app = Start-FluentDiffWorkspace $first $second
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '4\s+个文件\s+4\s+项差异'
    Invoke-FluentDiffWorkspaceAction '比较规则'
    Set-FluentDiffField '包含路径' '*.h;*.c'
    Set-FluentDiffField '排除路径' 'skip.c'
    Save-FluentDiffWorkspaceWindow '54-path-rules'
    Invoke-FluentDiffWorkspaceAction '应用规则' -Dialog
    Wait-FluentDiffWorkspaceStatus '2\s+个文件\s+2\s+项差异'
    Save-FluentDiffWorkspaceWindow '55-filtered'
    Invoke-FluentDiffWorkspaceAction '同步预览'
    Wait-FluentDiffWorkspaceStatus '同步预览\s+复制\s+2\s+删除\s+0\s+冲突\s+0\s+跳过\s+0'
    [void](Wait-FluentDiffWorkspaceControl -Name '选择 src/main.c')
    [void](Wait-FluentDiffWorkspaceControl -Name '选择 api.h')
    Save-FluentDiffWorkspaceWindow '56-filtered-sync'
    Invoke-FluentDiffWorkspaceAction '返回目录'
    Wait-FluentDiffWorkspaceStatus '2\s+个文件\s+2\s+项差异'
    if (@(Get-ChildItem -LiteralPath $first,$second -File -Force -Recurse).Count -ne 4 -or
        @(Get-ChildItem -LiteralPath $syncDir -Force).Count -ne 0) {
        throw 'A filtered preview unexpectedly changed the trees or created sync state.'
    }
    Assert-FluentDiffLibrary
    Write-Host 'PASS directory inclusion, exclusion and read-only sync preview scope'
}
finally { Stop-FluentDiffWorkspace }
