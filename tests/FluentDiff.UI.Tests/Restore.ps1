#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Restore.ps1 -Exe <path-to-FluentDiff.exe>
Restore a trusted, disposable three-tab session, then reopen the isolated last-exit record.
Do not supply paths to your own documents. No simulated keystrokes or desktop-wide queries.
#>
[CmdletBinding()]
param(
    [string] $Exe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$Exe) { $Exe = Join-Path $PSScriptRoot '..\..\artifacts\FluentDiff-0.8.0-win-x64\FluentDiff.exe' }
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('restore-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffRestoreSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffRestoreSmoke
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
        if ([FluentDiffRestoreSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffRestoreWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The restore app closed before capture $Name." }
    [FluentDiffRestoreSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffRestoreControl {
    param([string] $Name, [string] $StatusPattern, [switch] $Dialog, [switch] $Edit, [switch] $Checkbox, [switch] $Slider, [string] $Id = 'Status')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    if ($StatusPattern) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    } else {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    do {
        if ($app.HasExited -or -not [FluentDiffRestoreSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched window closed while waiting for $Name $StatusPattern."
        }
        try {
            $handles = @($window)
            if ($Dialog) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffRestoreSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffRestoreSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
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
                        elseif ($Slider) { [Windows.Automation.RangeValuePattern]::Pattern }
                        else { [Windows.Automation.InvokePattern]::Pattern }
                    if ($item.TryGetCurrentPattern($pattern, [ref]$action)) { return $item }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    Save-FluentDiffRestoreWindow 'timeout'
    throw "Timeout for $Name $Id $StatusPattern. Last text: $last"
}

function Invoke-FluentDiffRestoreAction {
    param([string] $Name, [switch] $Dialog)
    if ($Name -in '执行同步','确认执行') { throw 'This test must not execute a sync.' }
    $element = Wait-FluentDiffRestoreControl -Name $Name -Dialog:$Dialog
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "Invoked $Name"
    if ($Dialog) { Start-Sleep -Milliseconds 400 }
}

function Wait-FluentDiffRestoreStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffRestoreControl -StatusPattern $Pattern
    Write-Host $status.Current.Name
}

# Keep the test executable isolated from active builds and user projects.
# No samples are read, copied or modified. Both launches use only restored
# comparisons, so they never add an item to the general recent-path history.
$copyDir = Join-Path $runDir 'App'
$stateDir = Join-Path $runDir 'state'
[void](New-Item -Path $copyDir -ItemType Directory)
[void](New-Item -Path $stateDir -ItemType Directory)
foreach ($item in Get-ChildItem -LiteralPath $file.DirectoryName -File) {
    if ($item.Extension -in '.dll','.pri','.xbf','.winmd' -or
        $item.Name -in 'FluentDiff.exe','FluentDiff.runtimeconfig.json','FluentDiff.deps.json','createdump.exe','RestartAgent.exe') {
        Copy-Item -LiteralPath $item.FullName -Destination $copyDir
    }
}
foreach ($dir in Get-ChildItem -LiteralPath $file.DirectoryName -Directory) {
    if ($dir.Name -in 'Controls','Assets','Microsoft.UI.Xaml' -or $dir.Name -match '^[a-z]{2,3}(-[a-z]+){1,2}$') {
        Copy-Item -LiteralPath $dir.FullName -Destination $copyDir -Recurse
    }
}
$program = Join-Path $copyDir 'FluentDiff.exe'
$workspace = Join-Path $stateDir 'workspace.json'
$session = Join-Path $runDir '三个比较.fluentdiff'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
[IO.File]::WriteAllText($workspace, '{"Format":1,"Remember":true,"Sessions":[],"Rules":[],"Last":null}', $utf8)

$folderA = Join-Path $runDir 'Source'
$folderB = Join-Path $runDir 'Target'
[void](New-Item -Path $folderA -ItemType Directory)
[void](New-Item -Path $folderB -ItemType Directory)
foreach ($name in 'mod.c','mod_skip.c','other.c','mod.o','notes.md','app.uvprojx') {
    [IO.File]::WriteAllText((Join-Path $folderA $name), 'fixture for ' + $name, $utf8)
}
[IO.File]::WriteAllText((Join-Path $folderB 'mod-right.h'), '#pragma once', $utf8)
$textA = Join-Path $runDir 'A.txt'
$textB = Join-Path $runDir 'B.txt'
[IO.File]::WriteAllText($textA, (@('ALPHA','before-one','context','before-two','end') -join [char]10), $utf8)
[IO.File]::WriteAllText($textB, (@('alpha','after-one','context','after-two','end') -join [char]10), $utf8)
$imageA = Join-Path $runDir 'A.png'
$imageB = Join-Path $runDir 'B.png'

function New-FluentDiffImage {
    param([string] $Path, [Drawing.Color] $Color, [int] $Offset)
    $bitmap = [Drawing.Bitmap]::new(360, 200)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $brush = [Drawing.SolidBrush]::new($Color)
    try {
        $graphics.Clear([Drawing.Color]::WhiteSmoke)
        $graphics.FillRectangle($brush, 42 + $Offset, 40, 150, 120)
        $graphics.FillEllipse($brush, 170 + $Offset, 65, 70, 70)
        $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $brush.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
}
New-FluentDiffImage $imageA ([Drawing.Color]::RoyalBlue) 0
New-FluentDiffImage $imageB ([Drawing.Color]::SeaGreen) 48

$tabs = @(
    @{ Kind='Folders'; Left=$folderA; Right=$folderB; HideBuild=$true; Sort=0; Descending=$true
       Categories=4; Search='mod'; Selected='mod.c'
       Rules=@{ Name='源码检查'; Include='*.h;*.c;*.o'; Exclude='mod_skip.c' } }
    @{ Kind='Text'; Left=$textA; Right=$textB; OnlyChanges=$true; Difference=1
       Rules=@{ Name='不区分大小写'; IgnoreCase=$true }; LeftEncoding='Utf8'; RightEncoding='Utf8' }
    @{ Kind='Image'; Left=$imageA; Right=$imageB; Image='Overlay'; Blend=68; Tolerance=7
       Rules=@{ Name='精确比较' } }
)
$fixture = @{ Name='恢复检查'; Format=1; Active=1; Tabs=$tabs; Saved=[DateTimeOffset]::Now.ToString('o') }
[IO.File]::WriteAllText($session, ($fixture | ConvertTo-Json -Depth 8 -Compress), $utf8)
$originals = @{}
foreach ($item in Get-ChildItem -LiteralPath $folderA,$folderB -File) {
    $originals.Add($item.FullName, (Get-FileHash -LiteralPath $item.FullName).Hash)
}
foreach ($path in $session,$textA,$textB,$imageA,$imageB) {
    $originals.Add($path, (Get-FileHash -LiteralPath $path).Hash)
}

function Start-FluentDiffRestore {
    param([switch] $Import)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $program
    $start.WorkingDirectory = $copyDir
    $start.UseShellExecute = $false
    $start.EnvironmentVariables.Remove('FLUENTDIFF_DISABLE_RECENT')
    $start.EnvironmentVariables['FLUENTDIFF_WORKSPACE_HOME'] = $stateDir
    $start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = Join-Path $runDir 'sync-state'
    if ($Import) { $start.Arguments = '--session "' + $session + '"' }
    return [Diagnostics.Process]::Start($start)
}

function Assert-FluentDiffCheckpoint {
    param([int] $Active)
    $json = [IO.File]::ReadAllText($workspace, $utf8)
    $data = $json | ConvertFrom-Json
    $last = $data.Last
    if (!$data.Remember -or $data.Sessions.Count -ne 0 -or $data.Rules.Count -ne 0 -or
        !$last -or $last.Name -cne '上次退出' -or $last.Active -ne $Active -or $last.Tabs.Count -ne 3) {
        throw "Expected a three-tab checkpoint with active index $Active. See $workspace"
    }
    for ($i = 0; $i -lt 3; $i++) {
        $actual = $last.Tabs[$i]
        foreach ($key in $tabs[$i].Keys) {
            if ($key -eq 'Rules') {
                foreach ($name in $tabs[$i].Rules.Keys) {
                    if ($actual.Rules.$name -cne $tabs[$i].Rules[$name]) { throw "Tab $i rule $name changed." }
                }
            } elseif ($actual.$key -cne $tabs[$i][$key]) {
                throw "Tab $i $key expected '$($tabs[$i][$key])', got '$($actual.$key)'."
            }
        }
    }
    if ($json -match 'before-one|after-two|fixture for ') { throw 'Session contains source document contents.' }
    foreach ($path in $originals.Keys) {
        if ((Get-FileHash -LiteralPath $path).Hash -cne $originals[$path]) { throw "Fixture was modified: $path" }
    }
    Copy-Item -LiteralPath $workspace -Destination (Join-Path $runDir "checkpoint-$Active.json")
}

function Assert-FluentDiffTab {
    param([int] $Index)
    $pair = $tabs[$Index]
    foreach ($side in 'Left','Right') {
        $title = if ($side -eq 'Left') { '左侧路径' } else { '右侧路径' }
        $element = Wait-FluentDiffRestoreControl -Name $title -Edit
        $value = $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value -ine $pair[$side]) { throw "Tab $Index $side path mismatch: $value" }
    }
}

function Test-FluentDiffTabs {
    param([switch] $LastExit)
    # No tab clicks before this check. The saved active tab must be the middle text comparison.
    Wait-FluentDiffRestoreStatus '2\s+个差异块'
    Assert-FluentDiffTab 1
    [void](Wait-FluentDiffRestoreControl -Id 'ChangeInfo' -StatusPattern '左侧\s+第\s+4\s+行')
    $lines = Wait-FluentDiffRestoreControl -Id 'Lines' -StatusPattern '.*'
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::ListItem)
    $rows = $lines.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($rows.Count -ne 2) { throw "Only-changes view should have 2 rows, found $($rows.Count)." }
    # Let the transient restore notice clear the compare toolbar before capture.
    Start-Sleep -Seconds 3
    if ($LastExit) { Save-FluentDiffRestoreWindow '65-restored' }
    else { Save-FluentDiffRestoreWindow '61-active-text' }

    Invoke-FluentDiffRestoreAction 'Source'
    Wait-FluentDiffRestoreStatus '1\s+个文件\s+1\s+项差异\s+隐藏\s+[1-9]'
    Assert-FluentDiffTab 0
    $filter = Wait-FluentDiffRestoreControl -Name '查找' -Edit
    if ($filter.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -cne 'mod') {
        throw 'Folder search was not restored.'
    }
    $hide = Wait-FluentDiffRestoreControl -Name '隐藏中间文件' -Checkbox
    if ($hide.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [Windows.Automation.ToggleState]::On) {
        throw 'The restored folder did not hide intermediate files.'
    }
    if (!$LastExit) { Save-FluentDiffRestoreWindow '62-folder' }

    Invoke-FluentDiffRestoreAction 'A.png'
    Wait-FluentDiffRestoreStatus '差异像素.*容差\s+7'
    Assert-FluentDiffTab 2
    $slider = Wait-FluentDiffRestoreControl -Name '右图占比' -Slider
    if ($slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value -ne 68) {
        throw 'The restored overlay is not using the saved 68 percent blend.'
    }
    if (!$LastExit) {
        Save-FluentDiffRestoreWindow '63-overlay'
        Invoke-FluentDiffRestoreAction 'A.txt'
        Wait-FluentDiffRestoreStatus '2\s+个差异块'
        Assert-FluentDiffTab 1
    }
}

Write-Host "Restore fixture, screenshots and checkpoints: $runDir"
foreach ($import in $true, $false) {
    $app = Start-FluentDiffRestore -Import:$import
    try {
        $window = Get-FluentDiffWindow
        if ($import) {
            [void](Wait-FluentDiffRestoreControl -Name '恢复会话' -Dialog)
            Save-FluentDiffRestoreWindow '60-import'
        } else {
            Invoke-FluentDiffRestoreAction '比较会话'
            [void](Wait-FluentDiffRestoreControl -Name '恢复会话' -Dialog)
            Save-FluentDiffRestoreWindow '64-last-exit'
        }
        Invoke-FluentDiffRestoreAction '恢复会话' -Dialog
        Test-FluentDiffTabs -LastExit:(!$import)
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(15000)) { throw 'Failed to close normally and save a checkpoint.' }
        if ($app.ExitCode -ne 0) { throw "FluentDiff exit code $($app.ExitCode)." }
        # End on different tabs so an old checkpoint cannot pass the second assertion.
        if ($import) { Assert-FluentDiffCheckpoint 1 }
        else { Assert-FluentDiffCheckpoint 2 }
    }
    finally {
        try {
            if (!$app.HasExited) {
                [void]$app.CloseMainWindow()
                if (!$app.WaitForExit(4000)) { $app.Kill(); [void]$app.WaitForExit(3000) }
            }
        }
        finally { $app.Dispose() }
    }
}
Write-Host 'PASS --session import, three distinct tabs, explicit last-exit recovery and both exit checkpoints'
