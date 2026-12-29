#requires -Version 5.1
<#
Run from a Windows desktop session with the unpackaged app already built.
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Smoke.ps1 -Exe <path-to-FluentDiff.exe>
-CaptureOnly skips UI Automation and saves only the sample window.
-Extended also tests whitespace, unsaved appearance previews and pasted text.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [switch] $CaptureOnly,
    [switch] $Extended
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)

if (-not $CaptureOnly) {
    Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient
}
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
    param([string[]] $Names, [switch] $Action, [switch] $Selected, [switch] $Editable)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($app.HasExited -or -not [FluentDiffSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The sample closed while waiting for $($Names -join ' / ')."
        }
        try {
            # Scope every query to the launched HWND. No desktop element or keyboard input.
            $root = [Windows.Automation.AutomationElement]::FromHandle($window)
            foreach ($label in $Names) {
                $condition = [Windows.Automation.PropertyCondition]::new(
                    [Windows.Automation.AutomationElement]::NameProperty, $label)
                $matchesByName = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
                if ($label -eq '新建比较') {
                    # Earlier builds expose the caption alongside an icon or only in HelpText.
                    $buttons = [Windows.Automation.PropertyCondition]::new(
                        [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
                    $matchesByName = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $buttons) |
                        Where-Object { $_.Current.Name -like '*新建比较*' -or $_.Current.HelpText -eq '新建比较 (Ctrl+N)' }
                }
                foreach ($item in $matchesByName) {
                    $info = $item.Current
                    if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                    if ($Selected -and $info.ItemStatus -ne '已选中') { continue }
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
        catch [Windows.Automation.ElementNotAvailableException] {
            # A view may rebuild its child elements during asynchronous loading.
        }
        Start-Sleep -Milliseconds 125
    } while ($timer.Elapsed.TotalSeconds -lt 20)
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

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $file.FullName
$start.WorkingDirectory = $file.DirectoryName
$start.UseShellExecute = $false
$start.Arguments = '--sample'
$app = [Diagnostics.Process]::Start($start)
try {
    $window = Get-FluentDiffWindow
    if ($CaptureOnly) {
        Start-Sleep -Milliseconds 1600
        Save-FluentDiffWindow 'sample'
        return
    }
    [void](Wait-FluentDiffElement -Names '目录比较')
    [void](Wait-FluentDiffElement -Names '查看差异' -Action)
    Save-FluentDiffWindow '01-folders'
    Invoke-FluentDiffAction '查看差异'
    [void](Wait-FluentDiffElement -Names '文本差异','文本比较')
    [void](Wait-FluentDiffElement -Names '仅看差异' -Action)
    Save-FluentDiffWindow '02-text'
    if ($Extended) {
        [void](Wait-FluentDiffElement -Names '字节不同　4 个差异块')
        Invoke-FluentDiffAction '忽略行尾空白','行尾空白'
        [void](Wait-FluentDiffElement -Names '字节不同　3 个差异块')
        Invoke-FluentDiffAction '个性化'
        Invoke-FluentDiffAction '深色'
        Invoke-FluentDiffAction '海风'
        [void](Wait-FluentDiffElement -Names '深色' -Selected)
        [void](Wait-FluentDiffElement -Names '海风' -Selected)
        Save-FluentDiffWindow 'extended-dark-ocean'
        Invoke-FluentDiffAction '取消'
        Start-Sleep -Milliseconds 400
        [void](Wait-FluentDiffElement -Names '字节不同　3 个差异块')
        Save-FluentDiffWindow 'extended-restored'
    }
    Invoke-FluentDiffAction '仅看差异'
    [void](Wait-FluentDiffElement -Names '文本差异','文本比较')
    Save-FluentDiffWindow '03-differences'
    Invoke-FluentDiffAction '返回目录'
    [void](Wait-FluentDiffElement -Names '目录比较')
    [void](Wait-FluentDiffElement -Names '查看差异' -Action)
    Save-FluentDiffWindow '04-return'
    if ($Extended) {
        Invoke-FluentDiffAction '新建比较'
        Invoke-FluentDiffAction '粘贴文本'
        Set-FluentDiffValue '左侧文本' 'int mode = 1;'
        Set-FluentDiffValue '右侧文本' 'int mode = 2;'
        Invoke-FluentDiffAction '比较文本'
        [void](Wait-FluentDiffElement -Names '文本差异','文本比较')
        [void](Wait-FluentDiffElement -Names '粘贴文本　1 个差异块')
        Save-FluentDiffWindow 'extended-paste'
    }
    Write-Host 'FluentDiff UI smoke passed.'
}
finally {
    # Use only the Process handle returned by Start, even on a timeout.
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
