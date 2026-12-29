#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\Updater\CheckUI.ps1 -Exe <path-to-FluentDiff.exe>
Checks the published release with the built-in updater. Never clicks the download or restart action.
Only the newly launched process is automated. Captures are saved in artifacts\ui-tests\update-<guid>.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [ValidateSet('Latest','Available','Failure','Any')] [string] $Expected = 'Latest'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('update-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffUpdateSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffUpdateSmoke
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
        if ([FluentDiffUpdateSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffUpdateWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The update app closed before capture $Name." }
    [FluentDiffUpdateSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffUpdateControl {
    param([string] $Name, [string] $Id, [string] $Pattern, [switch] $Button)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    if ($Id) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    } else {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    do {
        if ($app.HasExited -or ![FluentDiffUpdateSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched app closed while waiting for $Name $Id."
        }
        try {
            $app.Refresh()
            $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
            $handles = @($window) + [FluentDiffUpdateSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            foreach ($handle in $handles) {
                if (![FluentDiffUpdateSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
                $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
                foreach ($item in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
                    $info = $item.Current
                    if ($info.ProcessId -ne $app.Id -or $info.IsOffscreen -or $info.BoundingRectangle.IsEmpty) { continue }
                    $last = $info.Name
                    if ($Name -and $last -ne $Name) { continue }
                    if ($Pattern -and $last -notmatch $Pattern) { continue }
                    if (!$Button) { return $item }
                    $invoke = $null
                    if ($info.IsEnabled -and $item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
                        return $item
                    }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 140
    } while ($timer.Elapsed.TotalSeconds -lt 48)
    Save-FluentDiffUpdateWindow 'timeout'
    throw "Timeout for $Name $Id $Pattern. Last read: $last"
}

function Invoke-FluentDiffUpdateAction {
    param([ValidateSet('检查更新','完成','关闭','稍后')] [string] $Name, [string] $Id)
    $button = Wait-FluentDiffUpdateControl -Name $Name -Id $Id -Button
    if ($button.Current.ProcessId -ne $app.Id -or $button.Current.Name -ne $Name) {
        throw 'The button changed before invocation.'
    }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $file.FullName
$start.WorkingDirectory = $file.DirectoryName
$start.UseShellExecute = $false
$start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
$start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = Join-Path $runDir 'state'
$info = $file.VersionInfo
$version = 'v{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
$app = [Diagnostics.Process]::Start($start)
try {
    Write-Host "Checking $version. Captures: $runDir"
    $window = Get-FluentDiffWindow
    Invoke-FluentDiffUpdateAction '检查更新'
    $result = (Wait-FluentDiffUpdateControl -Id 'Headline' -Pattern '^(已是最新版本|发现新版本|更新未完成)$').Current.Name
    $detail = (Wait-FluentDiffUpdateControl -Id 'Detail' -Pattern '\S').Current.Name
    Write-Host "$result - $detail"
    Save-FluentDiffUpdateWindow '30-update'
    $actual = switch ($result) {
        '已是最新版本' {
            Invoke-FluentDiffUpdateAction '完成' 'Action'
            'Latest'
        }
        '发现新版本' {
            [void](Wait-FluentDiffUpdateControl -Id 'Package' -Pattern '^(增量包|完整包)')
            $dismiss = Wait-FluentDiffUpdateControl -Id 'Dismiss' -Pattern '^(稍后|关闭)$' -Button
            Invoke-FluentDiffUpdateAction $dismiss.Current.Name 'Dismiss'
            'Available'
        }
        '更新未完成' {
            Invoke-FluentDiffUpdateAction '关闭' 'Dismiss'
            'Failure'
        }
    }
    if ($Expected -ne 'Any' -and $actual -ne $Expected) { throw "Expected $Expected. Received $result - $detail" }
    if ($actual -ne 'Failure' -and !$detail.Contains($version)) { throw "Missing current version $version in $detail" }
    Write-Host "PASS $actual"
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
