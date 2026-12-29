#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Merge.ps1 -Exe <path-to-FluentDiff.exe>
UI Automation for two-way text merging. All file edits use a new, private test fixture.
Do not supply paths to your own documents. No simulated keystrokes or clipboard access.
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
$runDir = Join-Path $target ('merge-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffMergeSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffMergeSmoke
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
        if ([FluentDiffMergeSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffMergeWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The merge app closed before capture $Name." }
    [FluentDiffMergeSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffMergeControl {
    param([string] $Name, [string] $Id, [string] $Pattern, [switch] $Dialog, [switch] $Editor)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    do {
        if ($app.HasExited -or -not [FluentDiffMergeSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched window closed while waiting for $Name $Id."
        }
        try {
            $handles = @($window)
            if ($Dialog) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffMergeSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffMergeSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
                $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
                # An external change may be caught either before or after the
                # confirmation dialog, so support waiting for either result.
                foreach ($byId in $true, $false) {
                    if ($byId) {
                        if (!$Id) { continue }
                        $property = [Windows.Automation.AutomationElement]::AutomationIdProperty
                        $label = $Id
                    } else {
                        if (!$Name) { continue }
                        $property = [Windows.Automation.AutomationElement]::NameProperty
                        $label = $Name
                    }
                    $condition = [Windows.Automation.PropertyCondition]::new($property, $label)
                    foreach ($item in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
                        $info = $item.Current
                        if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                        if ($byId) {
                            $last = $info.Name
                            if ($last -match $Pattern) { return $item }
                            continue
                        }
                        if (-not $info.IsEnabled) { continue }
                        $action = $null
                        if ($Editor) {
                            if ($info.ControlType -ne [Windows.Automation.ControlType]::Edit) { continue }
                            if ($item.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$action)) { return $item }
                        } elseif ($item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {
                            return $item
                        }
                    }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($timer.Elapsed.TotalSeconds -lt 20)
    Save-FluentDiffMergeWindow 'timeout'
    throw "Timeout for $Name $Id $Pattern. Last text: $last"
}

function Invoke-FluentDiffMergeAction {
    param([string] $Name, [switch] $Dialog)
    # The similarly named copy-to-clipboard commands are not merge operations.
    if ($Name -in '复制左侧','复制右侧') { throw 'Refusing to modify the clipboard.' }
    $element = Wait-FluentDiffMergeControl -Name $Name -Dialog:$Dialog
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "Invoked $Name"
    if ($Dialog) { Start-Sleep -Milliseconds 400 }
}

function Wait-FluentDiffMergeStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffMergeControl -Id 'Status' -Pattern $Pattern
    Write-Host $status.Current.Name
}

function ConvertTo-FluentDiffLines {
    param([string] $Value)
    # A multiline WinUI editor can present CR, LF or CRLF to UIA. Compare
    # logical lines here, and verify exact UTF-8 bytes on disk separately.
    return $Value.Replace("`r`n", "`n").Replace("`r", "`n")
}

function Test-FluentDiffEditor {
    param([string] $Side, [string] $Expected, [string] $Replacement, [switch] $Apply)
    Invoke-FluentDiffMergeAction "编辑$Side"
    $edit = Wait-FluentDiffMergeControl -Name ($Side + '编辑器') -Dialog -Editor
    $value = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    if ((ConvertTo-FluentDiffLines $value.Current.Value) -cne (ConvertTo-FluentDiffLines $Expected)) {
        throw "Unexpected $Side editor value. Actual: $($value.Current.Value)"
    }
    if ($PSBoundParameters.ContainsKey('Replacement')) {
        $value.SetValue($Replacement)
        if ((ConvertTo-FluentDiffLines $value.Current.Value) -cne (ConvertTo-FluentDiffLines $Replacement)) {
            throw "The $Side editor did not accept the supplied text."
        }
    }
    if ($Apply) {
        Save-FluentDiffMergeWindow '16-editor'
        Invoke-FluentDiffMergeAction '应用编辑' -Dialog
    } else {
        Invoke-FluentDiffMergeAction '取消编辑' -Dialog
        if ($PSBoundParameters.ContainsKey('Replacement') -and $Replacement -cne $Expected) {
            Invoke-FluentDiffMergeAction '放弃更改' -Dialog
        }
    }
}

function Test-FluentDiffBytes {
    param([string] $Path, [string] $Text)
    $expected = [Convert]::ToBase64String($utf8.GetBytes($Text))
    return [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -ceq $expected
}

function Assert-FluentDiffDisk {
    param([string] $ExpectedRight, [switch] $WaitForWrite)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($WaitForWrite) { Start-Sleep -Milliseconds 100 }
        if ((Test-FluentDiffBytes $left $originalLeft) -and (Test-FluentDiffBytes $right $ExpectedRight)) { return }
    } while ($WaitForWrite -and $timer.Elapsed.TotalSeconds -lt 10)
    throw "Unexpected source bytes in $runDir"
}

function Assert-FluentDiffBackup {
    param([int] $ExpectedCount)
    $backups = @(Get-ChildItem -LiteralPath $runDir -File -Filter '*.bak' -Force)
    if ($backups.Count -ne $ExpectedCount) { throw "Expected $ExpectedCount backups, found $($backups.Count)." }
    $expectedName = '^' + [regex]::Escape([IO.Path]::GetFileName($right)) + '\.\d{8}-\d{9}-[0-9a-f]{32}\.bak$'
    foreach ($backup in $backups) {
        if ($backup.Name -notmatch $expectedName) { throw "Unexpected backup name: $($backup.Name)" }
        if (-not (Test-FluentDiffBytes $backup.FullName $originalRight)) { throw 'Backup is not byte-identical to the original.' }
    }
    if (Get-ChildItem -LiteralPath $runDir -File -Filter '.fluentdiff-*.tmp' -Force) {
        throw 'Temporary save file remained in the fixture directory.'
    }
}

$left = Join-Path $runDir '左侧 A.txt'
$right = Join-Path $runDir '右侧 B.txt'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$originalLeft = "A1`r`ncommon`r`nA2"
$originalRight = "B1`r`ncommon`r`nB2"
$firstMerged = "A1`r`ncommon`r`nB2"
$edited = "A1`r`ncommon`r`n手动编辑 42"
$external = "外部程序写入，必须保留`r`nexternal version"
[IO.File]::WriteAllText($left, $originalLeft, $utf8)
[IO.File]::WriteAllText($right, $originalRight, $utf8)

$clean = '^(?!.*未保存).*字节不同\s+2 个差异块'
$oneDirty = '^(?=.*未保存)(?=.*1 个差异块)'
$allDirty = '^(?=.*未保存)(?=.*文本一致)'

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $file.FullName
$start.WorkingDirectory = $file.DirectoryName
$start.UseShellExecute = $false
$start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
$start.Arguments = '"{0}" "{1}"' -f $left, $right
$app = [Diagnostics.Process]::Start($start)
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffMergeStatus $clean
    Assert-FluentDiffDisk $originalRight

    # Search must update the targeted hunk, even when the first one had focus.
    Invoke-FluentDiffMergeAction '查找 (Ctrl+F)'
    $search = Wait-FluentDiffMergeControl -Name '查找' -Editor
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('no_such_hunk')
    [void](Wait-FluentDiffMergeControl -Id 'ChangeInfo' -Pattern '未找到匹配内容')
    $root = [Windows.Automation.AutomationElement]::FromHandle($window)
    foreach ($label in '复制到右侧','复制到左侧') {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$label)
        $item = $root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
        if (!$item -or $item.Current.IsEnabled) {throw "Stale hunk command after unsuccessful search: $label"}
    }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('B2')
    [void](Wait-FluentDiffMergeControl -Id 'ChangeInfo' -Pattern '找到.*B2')
    Invoke-FluentDiffMergeAction '复制到右侧'
    Wait-FluentDiffMergeStatus $oneDirty
    Test-FluentDiffEditor '右侧' ("B1" + [Environment]::NewLine + "common" + [Environment]::NewLine + "A2")
    Invoke-FluentDiffMergeAction '复制到左侧'
    Wait-FluentDiffMergeStatus '两侧未保存.*文本一致'
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $clean
    Assert-FluentDiffDisk $originalRight

    # Exercise both directions without saving. Confirm the selected block
    # changed in the destination editor while its source on disk stayed put.
    Invoke-FluentDiffMergeAction '复制到右侧'
    Wait-FluentDiffMergeStatus $oneDirty
    Assert-FluentDiffDisk $originalRight
    Save-FluentDiffMergeWindow '15-merge'
    Test-FluentDiffEditor '右侧' $firstMerged
    Invoke-FluentDiffMergeAction '交换左右'
    Wait-FluentDiffMergeStatus '左侧未保存\s+1 个差异块'
    Test-FluentDiffEditor '左侧' $firstMerged
    Invoke-FluentDiffMergeAction '忽略换行符'
    Test-FluentDiffEditor '左侧' $firstMerged
    Invoke-FluentDiffMergeAction '交换左右'
    Wait-FluentDiffMergeStatus '右侧未保存\s+1 个差异块'
    Invoke-FluentDiffMergeAction '忽略换行符'
    Test-FluentDiffEditor '右侧' $firstMerged
    Invoke-FluentDiffMergeAction '关闭比较 (Ctrl+W)'
    Invoke-FluentDiffMergeAction '取消' -Dialog
    [void]$app.CloseMainWindow()
    Invoke-FluentDiffMergeAction '取消' -Dialog
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $clean
    Invoke-FluentDiffMergeAction '重做'
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '全部到右侧'
    Wait-FluentDiffMergeStatus $allDirty
    Test-FluentDiffEditor '右侧' $originalLeft '取消这次编辑'
    Test-FluentDiffEditor '右侧' $originalLeft
    Assert-FluentDiffDisk $originalRight
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $clean

    Invoke-FluentDiffMergeAction '复制到左侧'
    Wait-FluentDiffMergeStatus $oneDirty
    [void](Wait-FluentDiffMergeControl -Name '保存左侧')
    Invoke-FluentDiffMergeAction '全部到左侧'
    Wait-FluentDiffMergeStatus $allDirty
    Test-FluentDiffEditor '左侧' $originalRight
    Assert-FluentDiffDisk $originalRight
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus $clean

    # Cancel one save and verify there is neither a write nor a backup.
    Test-FluentDiffEditor '右侧' $originalRight $edited -Apply
    Wait-FluentDiffMergeStatus $oneDirty
    Invoke-FluentDiffMergeAction '保存右侧'
    [void](Wait-FluentDiffMergeControl -Name '确认保存' -Dialog)
    Save-FluentDiffMergeWindow '17-save'
    Invoke-FluentDiffMergeAction '取消' -Dialog
    Wait-FluentDiffMergeStatus $oneDirty
    Assert-FluentDiffDisk $originalRight
    Assert-FluentDiffBackup 0

    Invoke-FluentDiffMergeAction '保存右侧'
    Invoke-FluentDiffMergeAction '确认保存' -Dialog
    Assert-FluentDiffDisk $edited -WaitForWrite
    Wait-FluentDiffMergeStatus '^(?!.*未保存)(?=.*1 个差异块)(?=.*已保存右侧)'
    Assert-FluentDiffBackup 1

    # Undo after saving must create unsaved work without rolling back the disk.
    Invoke-FluentDiffMergeAction '撤销'
    Wait-FluentDiffMergeStatus '^(?=.*未保存)(?=.*2 个差异块)'
    Test-FluentDiffEditor '右侧' $originalRight
    Assert-FluentDiffDisk $edited
    Invoke-FluentDiffMergeAction '返回'
    [void](Wait-FluentDiffMergeControl -Name '放弃更改' -Dialog)
    Save-FluentDiffMergeWindow '18-unsaved'
    Invoke-FluentDiffMergeAction '取消' -Dialog
    Wait-FluentDiffMergeStatus '未保存'
    Test-FluentDiffEditor '右侧' $originalRight

    # Simulate an independent writer on our own disposable file. The original
    # backup and this new version must survive the conflicting save attempt.
    [IO.File]::WriteAllText($right, $external, $utf8)
    Invoke-FluentDiffMergeAction '保存右侧'
    $choice = Wait-FluentDiffMergeControl -Name '确认保存' -Id 'ErrorText' -Pattern '\S' -Dialog
    if ($choice.Current.AutomationId -ne 'ErrorText') {
        Invoke-FluentDiffMergeAction '确认保存' -Dialog
    }
    $warning = Wait-FluentDiffMergeControl -Id 'ErrorText' -Pattern '\S'
    if ($warning.Current.Name -notmatch '外部修改|外部变更|重新加载') {
        throw "Unexpected save error: $($warning.Current.Name)"
    }
    Write-Host "Conflicting save rejected: $($warning.Current.Name)"
    Wait-FluentDiffMergeStatus '右侧未保存'
    Save-FluentDiffMergeWindow '19-conflict'
    Assert-FluentDiffDisk $external
    Assert-FluentDiffBackup 1

    # Recover edits into a new file after a conflict. Retain the original,
    # the external change and the previous backup.
    $recovered = Join-Path $runDir 'recover B.txt'
    Invoke-FluentDiffMergeAction '保存右侧'
    Invoke-FluentDiffMergeAction '另存为…' -Dialog
    $dest = Wait-FluentDiffMergeControl -Name '新文件路径' -Dialog -Editor
    $dest.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($recovered)
    Invoke-FluentDiffMergeAction '确认保存' -Dialog
    Wait-FluentDiffMergeStatus '已保存右侧'
    if (!(Test-FluentDiffBytes $recovered $originalRight)) { throw 'Save As changed the text.' }
    Assert-FluentDiffDisk $external
    Invoke-FluentDiffMergeAction '重做'
    Wait-FluentDiffMergeStatus $oneDirty

    Invoke-FluentDiffMergeAction '返回'
    Invoke-FluentDiffMergeAction '放弃更改' -Dialog
    [void](Wait-FluentDiffMergeControl -Name '选择文件')
    Assert-FluentDiffDisk $external
    Assert-FluentDiffBackup 1

    # Closing another tab or the last window must also protect input that
    # has not yet been applied to the merge history.
    Invoke-FluentDiffMergeAction '合并示例'
    Wait-FluentDiffMergeStatus '4 个差异块'
    Invoke-FluentDiffMergeAction '编辑左侧'
    $edit = Wait-FluentDiffMergeControl -Name '左侧编辑器' -Editor
    $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('尚未应用的输入')
    Invoke-FluentDiffMergeAction '新建比较'
    [void](Wait-FluentDiffMergeControl -Name '选择文件')
    [void]$app.CloseMainWindow()
    Invoke-FluentDiffMergeAction '放弃更改' -Dialog
    if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) { throw 'Window failed to close after explicit discard.' }
    Write-Host "FluentDiff merge UI tests passed. Fixtures and screenshots: $runDir"
}
finally {
    try {
        if (-not $app.HasExited) {
            [void]$app.CloseMainWindow()
            if (-not $app.WaitForExit(4000)) {
                $app.Kill()
                [void]$app.WaitForExit(3000)
            }
        }
    }
    finally { $app.Dispose() }
}
