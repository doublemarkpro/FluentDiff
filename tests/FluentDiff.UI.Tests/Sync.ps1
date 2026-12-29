#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Sync.ps1 -Exe <path-to-FluentDiff.exe>
UI Automation for folder synchronization. Every run creates its own disposable pair and backup store.
Do not supply paths to your own documents. No simulated keystrokes or desktop-wide queries.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('sync-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffSyncSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffSyncSmoke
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
        if ([FluentDiffSyncSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffSyncWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The sync app closed before capture $Name." }
    [FluentDiffSyncSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffSyncControl {
    param([string] $Name, [string] $StatusPattern, [switch] $Dialog, [switch] $Disabled)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    if ($StatusPattern) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Status')
    } else {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    do {
        if ($app.HasExited -or -not [FluentDiffSyncSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched window closed while waiting for $Name $StatusPattern."
        }
        try {
            $handles = @($window)
            if ($Dialog) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffSyncSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffSyncSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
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
                    if ($Disabled) {
                        if (!$info.IsEnabled -and $info.ControlType -eq [Windows.Automation.ControlType]::Button) { return $item }
                        continue
                    }
                    $action = $null
                    if ($info.IsEnabled -and $item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {
                        return $item
                    }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    Save-FluentDiffSyncWindow 'timeout'
    throw "Timeout for $Name $StatusPattern (disabled=$Disabled). Last text: $last"
}

function Invoke-FluentDiffSyncAction {
    param([string] $Name, [switch] $Dialog)
    $element = Wait-FluentDiffSyncControl -Name $Name -Dialog:$Dialog
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "Invoked $Name"
    if ($Dialog) { Start-Sleep -Milliseconds 400 }
}

function Wait-FluentDiffSyncStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffSyncControl -StatusPattern $Pattern
    Write-Host $status.Current.Name
}

function Wait-FluentDiffFolders {
    param([int] $Changes)
    Wait-FluentDiffSyncStatus "(?<!\d)$Changes\s+项差异"
}

function Wait-FluentDiffPlan {
    param([int] $Copies, [int] $Deletes, [int] $Conflicts)
    Wait-FluentDiffSyncStatus "同步预览\s+复制\s+$Copies\s+删除\s+$Deletes\s+冲突\s+$Conflicts(?!\d)"
    if ($Conflicts -gt 0) { [void](Wait-FluentDiffSyncControl -Name '执行同步' -Disabled) }
}

function Confirm-FluentDiffPlan {
    param([int] $Successes)
    Invoke-FluentDiffSyncAction '执行同步'
    Invoke-FluentDiffSyncAction '确认执行' -Dialog
    Wait-FluentDiffSyncStatus "同步完成\s+成功\s+$Successes\s+失败\s+0(?!\d)"
}

# Keep expected content separate from disk. Only the explicit external
# edits below write directly to a fixture. The app performs all sync I/O.
$left = Join-Path $runDir 'Left'
$right = Join-Path $runDir 'Right'
$state = Join-Path $runDir 'state'
$backupRoot = Join-Path $state 'SyncBackups'
[void][IO.Directory]::CreateDirectory((Join-Path $left 'sub'))
[void][IO.Directory]::CreateDirectory((Join-Path $right 'sub'))
[void][IO.Directory]::CreateDirectory($state)
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$expected = @{ Left = @{}; Right = @{} }
$backups = @{}

function Write-FluentDiffFixture {
    param(
        [ValidateSet('Left','Right')] [string] $Side,
        [ValidateSet('sub/pair.txt','zz-base.txt','delete-me.txt','00-first.txt')] [string] $Relative,
        [string] $Text
    )
    $path = Join-Path (Join-Path $runDir $Side) $Relative
    [IO.File]::WriteAllText($path, $Text, $utf8)
    $expected[$Side][$Relative] = $Text
}

function Assert-FluentDiffContent {
    param([string] $Path, [string] $ExpectedText)
    if (![IO.File]::Exists($Path)) { throw "Missing file: $Path" }
    $actual = [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path))
    if ($actual -cne [Convert]::ToBase64String($utf8.GetBytes($ExpectedText))) {
        throw "Unexpected bytes in $Path"
    }
}

function Assert-FluentDiffTrees {
    param([switch] $Pristine)
    foreach ($side in 'Left','Right') {
        $dir = Join-Path $runDir $side
        $files = @(Get-ChildItem -LiteralPath $dir -File -Recurse -Force)
        if ($files.Count -ne $expected[$side].Count) {
            throw "Unexpected file count in $side. Found: $($files.FullName -join ', ')"
        }
        foreach ($entry in $expected[$side].GetEnumerator()) {
            Assert-FluentDiffContent (Join-Path $dir $entry.Key) $entry.Value
        }
    }
    if ($Pristine -and @(Get-ChildItem -LiteralPath $state -Force).Count -ne 0) {
        throw 'The preview or cancelled confirmation wrote to the isolated state directory.'
    }
    $saved = @()
    if (Test-Path -LiteralPath $backupRoot) {
        $saved = @(Get-ChildItem -LiteralPath $backupRoot -File -Recurse -Force)
    }
    if ($saved.Count -ne $backups.Count) { throw "Unexpected number of backups: $($saved.Count)" }
    foreach ($key in $backups.Keys) {
        $found = @($saved | Where-Object { $_.FullName.EndsWith("\$key", [StringComparison]::OrdinalIgnoreCase) })
        if ($found.Count -ne 1) { throw "Expected exactly one backup for $key." }
        Assert-FluentDiffContent $found[0].FullName $backups[$key]
    }
}

Write-FluentDiffFixture Left 'sub/pair.txt' 'only on the left'
Write-FluentDiffFixture Right 'zz-base.txt' 'only on the right'
Write-Host "Sync test directory: $runDir"
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $file.FullName
$start.WorkingDirectory = $file.DirectoryName
$start.UseShellExecute = $false
$start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
$start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = $state
$start.Arguments = '"{0}" "{1}"' -f $left, $right
$app = [Diagnostics.Process]::Start($start)
try {
    $window = Get-FluentDiffWindow

    # Preview and cancellation must leave both roots and state unchanged.
    Wait-FluentDiffFolders 2
    Invoke-FluentDiffSyncAction '同步预览'
    Wait-FluentDiffPlan 2 0 0
    Save-FluentDiffSyncWindow '20-preview'
    Assert-FluentDiffTrees -Pristine
    Invoke-FluentDiffSyncAction '执行同步'
    [void](Wait-FluentDiffSyncControl -Name '确认执行' -Dialog)
    Save-FluentDiffSyncWindow '21-confirm'
    Assert-FluentDiffTrees -Pristine
    Invoke-FluentDiffSyncAction '取消' -Dialog
    Wait-FluentDiffPlan 2 0 0
    Assert-FluentDiffTrees -Pristine

    # Accept the same plan and establish a common version for both files.
    Confirm-FluentDiffPlan 2
    $expected.Right['sub/pair.txt'] = $expected.Left['sub/pair.txt']
    $expected.Left['zz-base.txt'] = $expected.Right['zz-base.txt']
    Assert-FluentDiffTrees
    if (!(Test-Path -LiteralPath (Join-Path $state 'SyncState') -PathType Container)) {
        throw 'The baseline was not recorded in the private sync store.'
    }
    Invoke-FluentDiffSyncAction '返回目录'
    Wait-FluentDiffFolders 0

    # Both sides changed after a real sync. The conflict must block the
    # action until skipped. Change a separate suggested copy to a deletion.
    Write-FluentDiffFixture Left 'sub/pair.txt' 'revised on left'
    Write-FluentDiffFixture Right 'sub/pair.txt' 'revised on the other side'
    Write-FluentDiffFixture Left 'delete-me.txt' 'keep this in the deletion backup'
    Invoke-FluentDiffSyncAction '重新比较'
    Wait-FluentDiffFolders 2
    Invoke-FluentDiffSyncAction '同步预览'
    Wait-FluentDiffPlan 1 0 1
    Save-FluentDiffSyncWindow '22-conflict'
    Invoke-FluentDiffSyncAction '选择 sub/pair.txt'
    Invoke-FluentDiffSyncAction '跳过'
    Wait-FluentDiffPlan 1 0 0
    Invoke-FluentDiffSyncAction '选择 delete-me.txt'
    Invoke-FluentDiffSyncAction '删除左侧'
    Wait-FluentDiffPlan 0 1 0
    Save-FluentDiffSyncWindow '23-delete'
    Assert-FluentDiffTrees
    Confirm-FluentDiffPlan 1
    $backups['Left\delete-me.txt'] = $expected.Left['delete-me.txt']
    $expected.Left.Remove('delete-me.txt')
    Assert-FluentDiffTrees
    Invoke-FluentDiffSyncAction '返回目录'
    Wait-FluentDiffFolders 1

    # A skipped conflict must still exist. Choose left as the winner and
    # verify the exact superseded bytes, including the nested backup path.
    Invoke-FluentDiffSyncAction '同步预览'
    Wait-FluentDiffPlan 0 0 1
    Invoke-FluentDiffSyncAction '选择 sub/pair.txt'
    Invoke-FluentDiffSyncAction '复制到右侧'
    Wait-FluentDiffPlan 1 0 0
    Assert-FluentDiffTrees
    Confirm-FluentDiffPlan 1
    $backups['Right\sub\pair.txt'] = $expected.Right['sub/pair.txt']
    $expected.Right['sub/pair.txt'] = $expected.Left['sub/pair.txt']
    Assert-FluentDiffTrees
    Invoke-FluentDiffSyncAction '返回目录'
    Wait-FluentDiffFolders 0

    # The later target changes while confirmation is open. Preflight must
    # abort the entire batch without even creating the first target.
    Write-FluentDiffFixture Left '00-first.txt' 'must not be copied'
    Write-FluentDiffFixture Left 'zz-base.txt' 'one-sided update for the right'
    Invoke-FluentDiffSyncAction '重新比较'
    Wait-FluentDiffFolders 2
    Invoke-FluentDiffSyncAction '同步预览'
    Wait-FluentDiffPlan 2 0 0
    Invoke-FluentDiffSyncAction '执行同步'
    [void](Wait-FluentDiffSyncControl -Name '确认执行' -Dialog)
    Assert-FluentDiffTrees
    Write-FluentDiffFixture Right 'zz-base.txt' 'external edit made after preview'
    Invoke-FluentDiffSyncAction '确认执行' -Dialog
    Wait-FluentDiffSyncStatus '同步中止\s+成功\s+0\s+失败\s+1(?!\d)'
    Save-FluentDiffSyncWindow '24-aborted'
    Assert-FluentDiffTrees

    # Rebuilding a one-file preview must keep its original scope. The
    # other pending file must not become part of the plan without consent.
    Invoke-FluentDiffSyncAction '返回目录'
    Wait-FluentDiffFolders 2
    Invoke-FluentDiffSyncAction '复制到右侧'
    Wait-FluentDiffPlan 1 0 0
    Invoke-FluentDiffSyncAction '重新比较'
    Wait-FluentDiffPlan 0 0 0
    Invoke-FluentDiffSyncAction '双向同步'
    Wait-FluentDiffPlan 0 0 1
    Invoke-FluentDiffSyncAction '选择 zz-base.txt'
    Invoke-FluentDiffSyncAction '跳过'
    Wait-FluentDiffPlan 0 0 0
    Invoke-FluentDiffSyncAction '左到右'
    Invoke-FluentDiffSyncAction '取消' -Dialog
    Wait-FluentDiffPlan 0 0 0
    Invoke-FluentDiffSyncAction '返回目录'
    Invoke-FluentDiffSyncAction '放弃选择' -Dialog
    Wait-FluentDiffFolders 2
    Assert-FluentDiffTrees
    Write-Host "Sync checks passed. Fixtures, backups and captures: $runDir"
}
finally {
    try {
        if (!$app.HasExited) {
            [void]$app.CloseMainWindow()
            if (!$app.WaitForExit(4000)) {
                $app.Kill()
                [void]$app.WaitForExit(3000)
            }
        }
    }
    finally { $app.Dispose() }
}
