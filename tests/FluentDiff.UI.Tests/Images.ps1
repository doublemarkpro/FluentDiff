#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Images.ps1 -Exe <path-to-FluentDiff.exe>
Launches only the supplied app. No synthetic keyboard input, desktop capture or external tool invocation.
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
$runDir = Join-Path $target ('images-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
[void][IO.Directory]::CreateDirectory($runDir)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffImageSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffImageSmoke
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
        if ([FluentDiffImageSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Wait-FluentDiffControl {
    param(
        [string] $Name,
        [string] $Kind = 'Visible',
        [string[]] $Ids,
        [string] $Pattern,
        [switch] $Popup
    )
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $lastText = ''
    if ($Ids) {
        $property = [Windows.Automation.AutomationElement]::AutomationIdProperty
        $labels = $Ids
    } else {
        $property = [Windows.Automation.AutomationElement]::NameProperty
        $labels = @($Name)
    }
    do {
        if ($app.HasExited -or -not [FluentDiffImageSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "Launched app closed while waiting for $($labels -join ' / ')."
        }
        try {
            $handles = @($window)
            if ($Popup) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffImageSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffImageSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
                $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
                foreach ($label in $labels) {
                    $condition = [Windows.Automation.PropertyCondition]::new($property, $label)
                    foreach ($item in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
                        $info = $item.Current
                        if ($info.ProcessId -ne $app.Id) { continue }
                        if ($Kind -eq 'Path' -and $info.ControlType -eq [Windows.Automation.ControlType]::Edit) {
                            # The unfocused path editor is transparent beneath a shortened label.
                            # Read its original value only. Never focus the editor or send a key.
                            $lastText = $item.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
                        } else {
                            if ($info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                            $lastText = $info.Name
                        }
                        if ($Pattern -and $lastText -notmatch $Pattern) { continue }
                        if ($Kind -eq 'Edit' -and $info.ControlType -ne [Windows.Automation.ControlType]::Edit) { continue }
                        if ($Kind -eq 'Slider' -and $info.ControlType -ne [Windows.Automation.ControlType]::Slider) { continue }
                        if ($Kind -eq 'Button' -or $Kind -eq 'Menu') {
                            if (-not $info.IsEnabled) { continue }
                            $action = $null
                            if (-not $item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action) -and
                                -not $item.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$action) -and
                                -not $item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$action) -and
                                -not ($Kind -eq 'Menu' -and $item.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$action))) { continue }
                        }
                        if ($Popup) { $script:flyoutHandle = $handle }
                        return $item
                    }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 125
    } while ($timer.Elapsed.TotalSeconds -lt 20)
    Save-FluentDiffWindow 'images-last-timeout'
    throw "Timed out waiting for $($labels -join '/') $Pattern in process $($app.Id). Last text: $lastText"
}

function Invoke-FluentDiffAction {
    param([string] $Name, [switch] $Popup)
    $kind = if ($Name -eq '外部工具') { 'Menu' } else { 'Button' }
    $item = Wait-FluentDiffControl -Name $Name -Kind $kind -Popup:$Popup
    $pattern = $null
    if ($kind -eq 'Menu' -and $item.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pattern)) {
        $pattern.Expand()
    } elseif ($item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        $pattern.Select()
    } elseif ($item.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
        if ($pattern.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $pattern.Toggle() }
    } else {
        $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    Write-Host "Invoked $Name"
}

function Save-FluentDiffWindow {
    param([string] $Name, [IntPtr] $Handle = $window)
    Start-Sleep -Milliseconds 350
    if ($app.HasExited) { throw "FluentDiff closed before capture $Name." }
    $path = Join-Path $target "$Name.png"
    [FluentDiffImageSmoke.Native]::Capture($Handle, $app.Id, $path)
    Write-Host "Saved $path"
}

function Wait-FluentDiffStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffControl -Ids 'Status' -Pattern $Pattern
    Write-Host $status.Current.Name
}

function Assert-FluentDiffPair {
    param([string] $Left, [string] $Right)
    [void](Wait-FluentDiffControl -Ids 'LeftPath','LeftTail' -Kind Path -Pattern ([regex]::Escape($Left) + '$'))
    [void](Wait-FluentDiffControl -Ids 'RightPath','RightTail' -Kind Path -Pattern ([regex]::Escape($Right) + '$'))
}

function Export-FluentDiffImageReport {
    param([string] $Extension)
    $dest = Join-Path $runDir "images.$Extension"
    Invoke-FluentDiffAction '导出报告'
    $edit = Wait-FluentDiffControl -Name '报告路径' -Kind Edit -Popup
    $pattern = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($dest)
    if ($pattern.Current.Value -ne $dest) { throw 'Could not set the report path.' }
    Invoke-FluentDiffAction ('保存 ' + $Extension.ToUpperInvariant() + '…') -Popup
    [void](Wait-FluentDiffControl -Name "已导出报告　$dest")
    $content = [IO.File]::ReadAllText($dest)
    foreach ($field in '差异像素','Board-A.png','Board-B.png') {
        if (!$content.Contains($field)) { throw "Missing $field in $dest." }
    }
    if ($content.Contains($file.DirectoryName) -or $content.Contains('data:image/')) { throw "Unexpected private data in $dest." }
    if ($Extension -eq 'html' -and $content -notmatch '<!doctype html>') { throw "Missing HTML DOCTYPE in $dest." }
    if ($Extension -eq 'csv' -and [BitConverter]::ToString([IO.File]::ReadAllBytes($dest),0,3) -ne 'EF-BB-BF') {
        throw "Missing UTF-8 BOM in $dest."
    }
    Write-Host "Verified $dest"
    # Wait for the closing flyout animation before opening the next one.
    Start-Sleep -Milliseconds 550
}

function Test-FluentDiffSampleImages {
    $different = '原始字节不同.*差异像素\s*[1-9][\d,.\s]*\s*/\s*\d'
    Wait-FluentDiffStatus $different
    Assert-FluentDiffPair 'Board-A.png' 'Board-B.png'
    foreach ($label in '并排','叠加','像素差异','适应窗口','实际大小','放大','缩小','导出报告','下一处差异 (F8)') {
        [void](Wait-FluentDiffControl -Name $label -Kind Button)
    }
    Invoke-FluentDiffAction '并排'
    Invoke-FluentDiffAction '适应窗口'
    Save-FluentDiffWindow '10-images'
    foreach ($action in '实际大小','放大','缩小','适应窗口') { Invoke-FluentDiffAction $action }

    Invoke-FluentDiffAction '叠加'
    $blend=Wait-FluentDiffControl -Name '右图占比' -Kind Slider
    $range=$blend.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $range.SetValue(25)
    Start-Sleep -Milliseconds 240
    [void](Wait-FluentDiffControl -Name '25%')
    $range.SetValue(50)
    Save-FluentDiffWindow '11-overlay'

    Invoke-FluentDiffAction '像素差异'
    $threshold=Wait-FluentDiffControl -Name '通道容差' -Kind Slider
    $range=$threshold.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $range.SetValue(255)
    Wait-FluentDiffStatus '容差内像素一致'
    $range.SetValue(0)
    Wait-FluentDiffStatus $different
    Save-FluentDiffWindow '12-pixel'
    Invoke-FluentDiffAction '下一处差异 (F8)'
    [void](Wait-FluentDiffControl -Ids 'PixelInfo' -Pattern '区域 1')
    Invoke-FluentDiffAction '下一处差异 (F8)'
    [void](Wait-FluentDiffControl -Ids 'PixelInfo' -Pattern '区域 2')
    Invoke-FluentDiffAction '适应窗口'

    Invoke-FluentDiffAction '交换左右'
    Assert-FluentDiffPair 'Board-B.png' 'Board-A.png'
    Wait-FluentDiffStatus $different
    Invoke-FluentDiffAction '交换左右'
    Assert-FluentDiffPair 'Board-A.png' 'Board-B.png'
    Wait-FluentDiffStatus $different
    Export-FluentDiffImageReport 'html'
    Export-FluentDiffImageReport 'csv'

    # Only open the menu. Never select a registered external application or
    # edit the user's settings. Closing this test process dismisses the menu.
    Invoke-FluentDiffAction '外部工具'
    [void](Wait-FluentDiffControl -Name '配置外部工具…' -Popup)
    Save-FluentDiffWindow '13-external-tools'
    if ($script:flyoutHandle -ne $window) {
        Save-FluentDiffWindow '13-external-menu' $script:flyoutHandle
    }
}

function New-FluentDiffPng {
    param([string] $Path, [int] $Width, [Drawing.Imaging.PixelFormat] $Format)
    $bitmap = [Drawing.Bitmap]::new($Width, 6, $Format)
    try {
        # The overlapping pixels are independent of image size. RGB and
        # opaque RGBA store them differently without altering decoded values.
        for ($y = 0; $y -lt 6; $y++) {
            for ($x = 0; $x -lt $Width; $x++) {
                $bitmap.SetPixel($x, $y, [Drawing.Color]::FromArgb(255, 13*$x, 24*$y, $x+$y+70))
            }
        }
        $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }
}

function Test-FluentDiffImageCase {
    param([string] $Case, [string] $Arguments)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $file.FullName
    $start.WorkingDirectory = $file.DirectoryName
    $start.UseShellExecute = $false
    $start.Arguments = $Arguments
    $app = [Diagnostics.Process]::Start($start)
    try {
        $window = Get-FluentDiffWindow
        switch ($Case) {
            'sample'    { Test-FluentDiffSampleImages }
            'identical' { Wait-FluentDiffStatus '原始字节相同.*像素相同' }
            'rgb-rgba'  { Wait-FluentDiffStatus '原始字节不同.*像素相同' }
            'far-pixel' { Wait-FluentDiffStatus '原始字节不同.*差异像素\s*1\s*/\s*1,?921' }
            'alpha'     { Wait-FluentDiffStatus '原始字节不同.*差异像素\s*1\s*/\s*1(?!\d).*最大通道差 127' }
            'resized'   { Wait-FluentDiffStatus '(?=.*原始字节不同)(?=.*差异像素\s*12\s*/\s*60(?!\d))(?=.*尺寸不同)' }
            'damaged'   {
                [void](Wait-FluentDiffControl -Ids 'Status','ErrorText','ChangeInfo' -Pattern '无法解码')
                Assert-FluentDiffPair 'RGB.png' 'Damaged.png'
                Save-FluentDiffWindow '14-damaged'
            }
        }
        Write-Host "Passed $Case image comparison."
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

$rgb = Join-Path $runDir 'RGB.png'
$rgba = Join-Path $runDir 'RGBA.png'
$same = Join-Path $runDir 'Same.png'
$large = Join-Path $runDir 'Larger.png'
$broken = Join-Path $runDir 'Damaged.png'
New-FluentDiffPng $rgb 8 ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
New-FluentDiffPng $rgba 8 ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
New-FluentDiffPng $large 10 ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
[IO.File]::Copy($rgb, $same)
[IO.File]::WriteAllBytes($broken, [byte[]](137,80,78,71,13,10,26,10,0,0,0))
if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($rgb)) -eq [Convert]::ToBase64String([IO.File]::ReadAllBytes($rgba))) {
    throw 'The PNG encoder unexpectedly generated identical RGB and RGBA streams.'
}

Test-FluentDiffImageCase 'sample' '--images'
Test-FluentDiffImageCase 'identical' ('"{0}" "{1}"' -f $rgb, $same)
Test-FluentDiffImageCase 'rgb-rgba' ('"{0}" "{1}"' -f $rgb, $rgba)
Test-FluentDiffImageCase 'resized' ('"{0}" "{1}"' -f $rgb, $large)
Test-FluentDiffImageCase 'damaged' ('"{0}" "{1}"' -f $rgb, $broken)
$edgeA=Join-Path $runDir 'Wide A.png'
$edgeB=Join-Path $runDir 'Wide B.png'
$canvas=[Drawing.Bitmap]::new(1921,1,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
try {
    $canvas.Save($edgeA,[Drawing.Imaging.ImageFormat]::Png)
    $canvas.SetPixel(1920,0,[Drawing.Color]::Red)
    $canvas.Save($edgeB,[Drawing.Imaging.ImageFormat]::Png)
} finally { $canvas.Dispose() }
Test-FluentDiffImageCase 'far-pixel' ('"{0}" "{1}"' -f $edgeA,$edgeB)
$alphaA=Join-Path $runDir 'Alpha A.png'
$alphaB=Join-Path $runDir 'Alpha B.png'
$canvas=[Drawing.Bitmap]::new(1,1,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
try {
    $canvas.SetPixel(0,0,[Drawing.Color]::FromArgb(128,255,0,0))
    $canvas.Save($alphaA,[Drawing.Imaging.ImageFormat]::Png)
    $canvas.SetPixel(0,0,[Drawing.Color]::Red)
    $canvas.Save($alphaB,[Drawing.Imaging.ImageFormat]::Png)
} finally { $canvas.Dispose() }
Test-FluentDiffImageCase 'alpha' ('"{0}" "{1}"' -f $alphaA,$alphaB)
Write-Host "FluentDiff image UI tests passed. Test data and reports: $runDir"
