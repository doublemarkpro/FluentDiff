#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Engineering.ps1 -Exe <path-to-FluentDiff.exe>
Run after building the app with the Sensor_v1.8 and Sensor_v1.9 samples installed alongside it.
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
$reports = Join-Path $target ('reports-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
[void][IO.Directory]::CreateDirectory($reports)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient
if (-not ('FluentDiffSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffSmoke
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
        if ([FluentDiffSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Wait-FluentDiffElement {
    param([string[]] $Names, [switch] $Action, [switch] $Editable)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($app.HasExited -or -not [FluentDiffSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The sample closed while waiting for $($Names -join ' / ')."
        }
        try {
            $handles = @($window)
            if ($Names -match '报告路径|保存 HTML|保存 CSV') {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
            if (-not [FluentDiffSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
            $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
            foreach ($label in $Names) {
                $condition = [Windows.Automation.PropertyCondition]::new(
                    [Windows.Automation.AutomationElement]::NameProperty, $label)
                $matchesByName = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
                foreach ($item in $matchesByName) {
                    $info = $item.Current
                    if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                    if ($Editable -and $info.ControlType -ne [Windows.Automation.ControlType]::Edit) { continue }
                    if ($Action) {
                        if (-not $info.IsEnabled) { continue }
                        $pattern = $null
                        if (-not $item.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$pattern) -and
                            -not $item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
                            continue
                        }
                    }
                    return $item
                }
            }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] {
            # A view may rebuild its child elements during asynchronous loading.
        }
        Start-Sleep -Milliseconds 125
    } while ($timer.Elapsed.TotalSeconds -lt 20)
    Save-FluentDiffWindow 'last-timeout'
    throw "UI Automation timed out waiting for $($Names -join ' / ') in process $($app.Id)."
}

function Invoke-FluentDiffAction {
    param([string[]] $Name)
    $item = Wait-FluentDiffElement -Names $Name -Action
    $pattern = $null
    if ($item.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
        $pattern.Toggle()
    }
    else {
        $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    Write-Host "Invoked $Name"
}

function Set-FluentDiffValue {
    param([string] $Name, [string] $Value)
    $edit = Wait-FluentDiffElement -Names $Name -Editable
    $pattern = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
    if ($pattern.Current.Value -ne $Value) { throw "Failed to set $Name." }
}

function Save-FluentDiffWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 350
    if ($app.HasExited) { throw "FluentDiff closed before capture $Name." }
    $path = Join-Path $target "$Name.png"
    [FluentDiffSmoke.Native]::Capture($window, $app.Id, $path)
    Write-Host "Saved $path"
}


function Wait-FluentDiffRow {
    param([string] $Fragment)
    Start-Sleep -Milliseconds 240
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $list = Wait-FluentDiffElement -Names '工程差异'
        try {
            $rows = $list.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
            foreach ($row in $rows) {
                $info = $row.Current
                if ($info.ProcessId -eq $app.Id -and -not $info.IsOffscreen -and
                    -not $info.BoundingRectangle.IsEmpty -and $info.Name.Contains($Fragment)) {
                    Write-Host "Found MAP row $Fragment"
                    return
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 125
    } while ($timer.Elapsed.TotalSeconds -lt 10)
    throw "Cannot find a visible MAP entry for $Fragment."
}

function Export-FluentDiffTestReport {
    param([string] $Name, [string] $Extension, [string] $Expected)
    $dest = Join-Path $reports "$Name.$Extension"
    Invoke-FluentDiffAction '导出报告'
    Start-Sleep -Milliseconds 270
    Set-FluentDiffValue '报告路径' $dest
    Invoke-FluentDiffAction ('保存 ' + $Extension.ToUpperInvariant() + '…')
    [void](Wait-FluentDiffElement -Names "已导出报告　$dest")
    $content = [IO.File]::ReadAllText($dest)
    if (!$content.Contains($Expected) -or $content.Contains($file.DirectoryName)) { throw "Unexpected report $dest" }
    Write-Host "Verified $dest"
    Start-Sleep -Milliseconds 520
}

function Test-FluentDiffMap {
    [void](Wait-FluentDiffElement -Names '工程差异')
    foreach ($name in '函数','模块','段','变量','仅看差异','导出报告') {
        [void](Wait-FluentDiffElement -Names $name -Action)
    }
    [void](Wait-FluentDiffElement -Names '+320 B')
    [void](Wait-FluentDiffElement -Names '+64 B')
    Wait-FluentDiffRow 'calibrate'
    Save-FluentDiffWindow '05-map'
    Export-FluentDiffTestReport 'map' 'html' 'calibrate'
    Export-FluentDiffTestReport 'map' 'csv' 'sample_window'
    Invoke-FluentDiffAction '模块'
    Wait-FluentDiffRow 'sensor.o'
    Invoke-FluentDiffAction '段'
    Wait-FluentDiffRow '.bss'
    Invoke-FluentDiffAction '变量'
    Wait-FluentDiffRow 'sample_window'
    Invoke-FluentDiffAction '仅看差异'
    Save-FluentDiffWindow '05-map-variables'
    Wait-FluentDiffRow 'sample_window'
    Invoke-FluentDiffAction '函数'
    Wait-FluentDiffRow 'calibrate'
}

function Test-FluentDiffHex {
    [void](Wait-FluentDiffElement -Names $firmwareStatus)
    [void](Wait-FluentDiffElement -Names '工程差异')
    [void](Wait-FluentDiffElement -Names '导出报告' -Action)
    Export-FluentDiffTestReport 'firmware' 'html' '0x08001A0A'
    Invoke-FluentDiffAction '下一处差异 (F8)'
    Set-FluentDiffValue '查找' '0x08001240'
    Invoke-FluentDiffAction '定位'
    Invoke-FluentDiffAction '仅看差异'
    Start-Sleep -Milliseconds 250
    [void](Wait-FluentDiffElement -Names $firmwareStatus)
    Save-FluentDiffWindow '06-firmware'
    # Applying equal offsets preserves all relative addresses and the two ranges.
    Set-FluentDiffValue '左侧偏移' '0'
    Set-FluentDiffValue '右侧偏移' '0'
    Invoke-FluentDiffAction '应用偏移'
    Start-Sleep -Milliseconds 350
    [void](Wait-FluentDiffElement -Names $firmwareStatus)
}

function Test-FluentDiffBinary {
    [void](Wait-FluentDiffElement -Names '原始字节不同　3 个差异字节 · 2 个区间')
    [void](Wait-FluentDiffElement -Names '工程差异')
    Save-FluentDiffWindow '07-binary'
    Export-FluentDiffTestReport 'binary' 'csv' '0x00000010'
    $mode = Wait-FluentDiffElement -Names '比较方式'
    $action = $null
    if ($mode.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$action)) {
        $action.Expand()
    }
    elseif ($mode.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {
        $action.Invoke()
    }
    else {
        Write-Warning 'Skipping optional mode change. No accessible drop-down pattern.'
        return
    }
    # Some WinUI builds put flyouts in a separate HWND. Never widen this query
    # to desktop scope or synthesize a key press to reach that popup.
    $byName = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty, '固件地址')
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 100
        if ($app.HasExited -or -not [FluentDiffSmoke.Native]::IsOwner($window, $app.Id)) {
            throw 'The launched binary view closed while choosing its mode.'
        }
        $root = [Windows.Automation.AutomationElement]::FromHandle($window)
        foreach ($candidate in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $byName)) {
            $info = $candidate.Current
            if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty -or -not $info.IsEnabled) { continue }
            if ($candidate.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {
                $action.Invoke()
            }
            elseif ($candidate.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$action)) {
                $action.Select()
            }
            elseif ($candidate.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$action)) {
                $action.Toggle()
            }
            else { continue }
            [void](Wait-FluentDiffElement -Names $firmwareStatus)
            Save-FluentDiffWindow '07-binary-firmware'
            return
        }
    }
    Write-Warning 'Skipping optional mode change. The popup is outside the application window UIA tree.'
}

$firmwareStatus = '原始字节不同　映像不同　3 个差异字节 · 2 个区间'
foreach ($extension in 'map','hex','bin','mixed','folder') {
    $left = Join-Path $file.DirectoryName "Samples\Sensor_v1.8\Release\Sensor.$extension"
    $right = Join-Path $file.DirectoryName "Samples\Sensor_v1.9\Release\Sensor.$extension"
    if ($extension -eq 'mixed') {
        $left = Join-Path $file.DirectoryName 'Samples\Sensor_v1.9\Release\Sensor.hex'
        $right = Join-Path $file.DirectoryName 'Samples\Sensor_v1.9\Release\Sensor.bin'
    }
    if ($extension -eq 'folder') {
        $left = Join-Path $file.DirectoryName 'Samples\Sensor_v1.8'
        $right = Join-Path $file.DirectoryName 'Samples\Sensor_v1.9'
    }
    foreach ($path in $left, $right) {
        if (-not (Test-Path -LiteralPath $path)) { throw "Missing sample: $path" }
    }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $file.FullName
    $start.WorkingDirectory = $file.DirectoryName
    $start.UseShellExecute = $false
    $start.Arguments = '"{0}" "{1}"' -f $left, $right
    $app = [Diagnostics.Process]::Start($start)
    try {
        $window = Get-FluentDiffWindow
        switch ($extension) {
            'map' { Test-FluentDiffMap }
            'hex' { Test-FluentDiffHex }
            'bin' { Test-FluentDiffBinary }
            'folder' {
                Export-FluentDiffTestReport 'folder' 'html' 'Core/config.h'
                Invoke-FluentDiffAction '查看差异'
                [void](Wait-FluentDiffElement -Names '字节不同　4 个差异块')
                Export-FluentDiffTestReport 'text' 'html' '差异块'
                if ([IO.File]::ReadAllText((Join-Path $reports 'text.html')).Contains('#define')) { throw 'Unexpected source code' }
            }
            'mixed' {
                [void](Wait-FluentDiffElement -Names '导出报告' -Action)
                Set-FluentDiffValue '右侧偏移' '0x08001230'
                Invoke-FluentDiffAction '应用偏移'
                [void](Wait-FluentDiffElement -Names '原始字节不同　映像相同　0 个差异字节 · 0 个区间')
                Save-FluentDiffWindow '08-mixed'
                Invoke-FluentDiffAction '交换左右'
                [void](Wait-FluentDiffElement -Names '原始字节不同　映像相同　0 个差异字节 · 0 个区间')
                Invoke-FluentDiffAction '导出报告'
                [void](Wait-FluentDiffElement -Names '保存 HTML…' -Action)
                [void](Wait-FluentDiffElement -Names '保存 CSV…' -Action)
                Save-FluentDiffWindow '09-export'
            }
        }
        Write-Host "Passed $extension smoke."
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
}
Write-Host 'FluentDiff engineering UI smoke passed.'
