#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\FluentDiff.UI.Tests\Three.ps1 -Exe <path-to-FluentDiff.exe>
Use -GitToolOnly to test real git mergetool invocations with isolated, repository-local settings.
UI Automation for --three, --mergetool and --git. Only the new disposable fixture and repository are changed.
Do not supply paths to your own documents. No simulated keystrokes or clipboard access.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [switch] $GitToolOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -ne 'FluentDiff.exe') {
    throw 'Pass the path to FluentDiff.exe via -Exe.'
}
$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('three-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffThreeSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffThreeSmoke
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
        if ([FluentDiffThreeSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffThreeWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The three-way app closed before capture $Name." }
    [FluentDiffThreeSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
}

function Wait-FluentDiffThreeControl {
    param([string] $Name, [string] $Id, [string] $Pattern, [switch] $Dialog)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    do {
        if ($app.HasExited -or -not [FluentDiffThreeSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched window closed while waiting for $Name $Id."
        }
        try {
            $handles = @($window)
            if ($Dialog) {
                $app.Refresh()
                $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
                $handles += [FluentDiffThreeSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            }
            foreach ($handle in $handles) {
                if (-not [FluentDiffThreeSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
                $root = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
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
                        if ($item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {
                            return $item
                        }
                    }
                }
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ($timer.Elapsed.TotalSeconds -lt 20)
    Save-FluentDiffThreeWindow 'timeout'
    throw "Timeout for $Name $Id $Pattern. Last text: $last"
}

function Invoke-FluentDiffThreeAction {
    param([string] $Name, [switch] $Dialog)
    # The similarly named copy-to-clipboard commands are not merge operations.
    if ($Name -in '复制左侧','复制右侧') { throw 'Refusing to modify the clipboard.' }
    $element = Wait-FluentDiffThreeControl -Name $Name -Dialog:$Dialog
    $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Host "Invoked $Name"
    if ($Dialog) { Start-Sleep -Milliseconds 400 }
}

function Wait-FluentDiffThreeStatus {
    param([string] $Pattern)
    $status = Wait-FluentDiffThreeControl -Id 'Status' -Pattern $Pattern
    Write-Host $status.Current.Name
}

$utf8 = [Text.UTF8Encoding]::new($false, $true)
$pending = '待解决\s*1(?!\d)'
$resolved = '待解决\s*0(?!\d)'
$gitConfig = Join-Path $runDir 'empty.gitconfig'
[IO.File]::WriteAllText($gitConfig, '', $utf8)

# Child-only settings. Never let a parent GIT_DIR, GIT_WORK_TREE, custom
# index, hooks or global filters redirect the test into another checkout.
function New-FluentDiffChild {
    param([string] $Program, [string] $WorkingDirectory, [string[]] $Arguments)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Program
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false
    foreach ($key in @($start.EnvironmentVariables.Keys)) {
        if ($key -like 'GIT_*') { $start.EnvironmentVariables.Remove($key) }
    }
    $start.EnvironmentVariables['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.EnvironmentVariables['GIT_CONFIG_GLOBAL'] = $gitConfig
    $start.EnvironmentVariables['GIT_TERMINAL_PROMPT'] = '0'
    $start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
    $start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = Join-Path $runDir 'state'
    # All arguments are literals or paths generated here, never raw input.
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_.Replace('"','\"') + '"' }) -join ' '
    return $start
}

function Invoke-FluentDiffGit {
    param([string[]] $Arguments, [int] $ExpectedExit = 0)
    $prefix = @('--no-pager','-c','user.name=FluentDiff UI Test','-c','user.email=fluentdiff-ui@example.invalid',
        '-c','core.autocrlf=false','-c','commit.gpgSign=false','-c','core.fsmonitor=false')
    $start = New-FluentDiffChild $git $repo ($prefix + $Arguments)
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $utf8
    $start.StandardErrorEncoding = $utf8
    $proc = [Diagnostics.Process]::Start($start)
    try {
        $output = $proc.StandardOutput.ReadToEndAsync()
        $errors = $proc.StandardError.ReadToEndAsync()
        if (!$proc.WaitForExit(20000)) { $proc.Kill(); throw "Git timeout: $Arguments" }
        if ($proc.ExitCode -ne $ExpectedExit) { throw "git $Arguments failed ($($proc.ExitCode)): $($errors.Result)" }
        return $output.Result
    }
    finally { $proc.Dispose() }
}

function Start-FluentDiffThree {
    param([string[]] $Arguments)
    $start = New-FluentDiffChild $file.FullName $file.DirectoryName $Arguments
    return [Diagnostics.Process]::Start($start)
}

function Stop-FluentDiffThree {
    # Ordinary cleanup never targets another window or a process by name.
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

function Assert-FluentDiffBytes {
    param([string] $Path, [string] $Text)
    $expected = [Convert]::ToBase64String($utf8.GetBytes($Text))
    if (![IO.File]::Exists($Path) -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -cne $expected) {
        throw "Unexpected file bytes: $Path"
    }
}

function Assert-FluentDiffResolved {
    param([string] $Path, [string] $Text)
    Assert-FluentDiffBytes $Path $Text
    if ([IO.File]::ReadAllText($Path, $utf8) -match '(?m)^(<<<<<<<|\|\|\|\|\|\|\||=======|>>>>>>>)') {
        throw "Conflict markers survived resolution: $Path"
    }
}

# Place enough unchanged context between edits for both diff3 and Git.
function Get-FluentDiffSource {
    param([string] $Mode, [string] $Feature)
    return @('begin', "mode=$Mode", 'context A', 'context B', 'context C', 'context D', "feature=$Feature", 'end', '') -join [char]10
}

$basis = Join-Path $runDir '共同版本 base.txt'
$local = Join-Path $runDir '本地 local.txt'
$remote = Join-Path $runDir '传入 remote.txt'
$destination = Join-Path $runDir '合并结果.txt'
$toolDestination = Join-Path $runDir '工具结果.txt'
$original = Get-FluentDiffSource 'base' 'off'
$ours = Get-FluentDiffSource 'local' 'enabled'
$theirs = Get-FluentDiffSource 'incoming' 'off'
$merged = Get-FluentDiffSource 'incoming' 'enabled'
[IO.File]::WriteAllText($basis, $original, $utf8)
[IO.File]::WriteAllText($local, $ours, $utf8)
[IO.File]::WriteAllText($remote, $theirs, $utf8)
function Assert-FluentDiffInputs {
    Assert-FluentDiffBytes $basis $original
    Assert-FluentDiffBytes $local $ours
    Assert-FluentDiffBytes $remote $theirs
}

Write-Host "Three-way fixtures and captures: $runDir"
if (!$GitToolOnly) {
    $app = Start-FluentDiffThree @('--three', $basis, $local, $remote, $destination)
    try {
        $window = Get-FluentDiffWindow
        Wait-FluentDiffThreeStatus $pending
        Save-FluentDiffThreeWindow '31-three'
        Invoke-FluentDiffThreeAction '采用传入'
        Wait-FluentDiffThreeStatus $resolved
        Invoke-FluentDiffThreeAction '撤销'
        Wait-FluentDiffThreeStatus $pending
        Invoke-FluentDiffThreeAction '重做'
        Wait-FluentDiffThreeStatus $resolved
        if (Test-Path -LiteralPath $destination) { throw 'Resolving the conflict wrote the output before saving.' }
        Save-FluentDiffThreeWindow '32-resolved'
        Invoke-FluentDiffThreeAction '保存结果'
        Wait-FluentDiffThreeStatus '已保存'
        Assert-FluentDiffResolved $destination $merged
        Assert-FluentDiffInputs
        Write-Host 'PASS --three: undo/redo, explicit conflict choice, automatic local edit and new output'
    }
    finally { Stop-FluentDiffThree }

    # A mergetool cancellation must be distinguishable from a completed save.
    $untouched = 'existing worktree file: preserve on cancellation'
    [IO.File]::WriteAllText($toolDestination, $untouched, $utf8)
    $toolArguments = @('--mergetool', $basis, $local, $remote, $toolDestination)
    $app = Start-FluentDiffThree $toolArguments
    try {
        $window = Get-FluentDiffWindow
        Wait-FluentDiffThreeStatus $pending
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(12000)) { throw 'The cancelled mergetool did not exit.' }
        if ($app.ExitCode -eq 0) { throw 'Cancellation reported a successful merge.' }
        Assert-FluentDiffBytes $toolDestination $untouched
        Assert-FluentDiffInputs
        Write-Host "PASS --mergetool: cancellation returned $($app.ExitCode) without writing"
    }
    finally { Stop-FluentDiffThree }

    $app = Start-FluentDiffThree $toolArguments
    try {
        $window = Get-FluentDiffWindow
        Wait-FluentDiffThreeStatus $pending
        Invoke-FluentDiffThreeAction '采用本地'
        Wait-FluentDiffThreeStatus $resolved
        Invoke-FluentDiffThreeAction '保存结果'
        [void](Wait-FluentDiffThreeControl -Name '覆盖并保存' -Dialog)
        Assert-FluentDiffBytes $toolDestination $untouched
        Save-FluentDiffThreeWindow '33-mergetool-confirm'
        Invoke-FluentDiffThreeAction '覆盖并保存' -Dialog
        if (!$app.WaitForExit(15000)) { throw 'A successful mergetool save did not automatically exit.' }
        if ($app.ExitCode -ne 0) { throw "Mergetool failed with exit code $($app.ExitCode)." }
        Assert-FluentDiffResolved $toolDestination $ours
        Assert-FluentDiffInputs
        Write-Host 'PASS --mergetool: confirmed overwrite and zero exit code'
    }
    finally { Stop-FluentDiffThree }
}

function Test-FluentDiffGitTool {
    # Isolate the executable as well as the checkout. No copy of a user's
    # Samples or other private files is needed for Git integration.
    $appDir = Join-Path $runDir 'Git Tool'
    [void](New-Item -Path $appDir -ItemType Directory -ErrorAction Stop)
    foreach ($item in Get-ChildItem -LiteralPath $file.DirectoryName -File) {
        if ($item.Extension -in '.dll','.pri','.xbf','.winmd' -or
            $item.Name -in 'FluentDiff.exe','FluentDiff.runtimeconfig.json','FluentDiff.deps.json','createdump.exe','RestartAgent.exe') {
            Copy-Item -LiteralPath $item.FullName -Destination $appDir
        }
    }
    # Portable packages also ship WinUI assets and satellite resources.
    foreach ($sub in Get-ChildItem -LiteralPath $file.DirectoryName -Directory) {
        if ($sub.Name -in 'Controls','Assets','Microsoft.UI.Xaml' -or $sub.Name -match '^[a-z]{2,3}(-[a-z]+){1,2}$') {
            Copy-Item -LiteralPath $sub.FullName -Destination $appDir -Recurse
        }
    }
    $cli = Join-Path $appDir 'FluentDiff.exe'
    $quoted = $cli.Replace('\','/').Replace('$','\$').Replace([string][char]96, ('\' + [char]96))
    $command = '"' + $quoted + '" --mergetool "$BASE" "$LOCAL" "$REMOTE" "$MERGED"'
    [void](Invoke-FluentDiffGit @('config', '--local', 'mergetool.fluentdiff.cmd', $command))
    [void](Invoke-FluentDiffGit @('config', '--local', 'mergetool.fluentdiff.trustExitCode', 'true'))
    if ((Invoke-FluentDiffGit @('config', '--local', '--get', 'mergetool.fluentdiff.cmd')).TrimEnd() -cne $command) {
        throw 'The literal Git placeholders did not survive configuration.'
    }
    Write-Host "mergetool.fluentdiff.cmd = $command"

    # Git starts the app via its own shell. Match only our private, random
    # executable path, then recheck PID ownership on every UIA operation.
    $filter = "ExecutablePath = '" + $cli.Replace('\','\\').Replace("'","\'") + "'"
    foreach ($cancel in $true, $false) {
        $start = New-FluentDiffChild $git $repo @('mergetool', '--tool=fluentdiff', '--no-prompt', '--', $relative)
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.StandardOutputEncoding = $utf8
        $start.StandardErrorEncoding = $utf8
        $start.CreateNoWindow = $true
        $driver = [Diagnostics.Process]::Start($start)
        try {
            $driver.StandardInput.Close()
            $log = $driver.StandardOutput.ReadToEndAsync()
            $errors = $driver.StandardError.ReadToEndAsync()
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                if ($driver.HasExited) { throw "Git exited before opening FluentDiff. $($log.Result) $($errors.Result)" }
                $found = @(Get-CimInstance -ClassName Win32_Process -Filter $filter -Property ProcessId,CommandLine)
                if ($found.Count -gt 0) { break }
                Start-Sleep -Milliseconds 150
            } while ($timer.Elapsed.TotalSeconds -lt 20)
            if ($found.Count -ne 1 -or $found[0].CommandLine -notmatch '--mergetool') {
                throw 'Expected a single Git-launched instance of the copied executable.'
            }
            $app = [Diagnostics.Process]::GetProcessById($found[0].ProcessId)
            if ($app.MainModule.FileName -ine $cli) { $app.Dispose(); throw 'Unexpected child executable.' }
            try {
                # Keep a handle while the process is alive. On .NET Framework a
                # process found by PID otherwise loses ExitCode on quick exit.
                [void]$app.Handle
                $window = Get-FluentDiffWindow
                Wait-FluentDiffThreeStatus $pending
                if ($cancel) {
                    if (!$app.CloseMainWindow()) { throw 'Could not close the test mergetool.' }
                } else {
                    Save-FluentDiffThreeWindow '36-git-mergetool'
                    Invoke-FluentDiffThreeAction '采用本地'
                    Wait-FluentDiffThreeStatus $resolved
                    Invoke-FluentDiffThreeAction '保存结果'
                    [void](Wait-FluentDiffThreeControl -Name '覆盖并保存' -Dialog)
                    Assert-FluentDiffBytes $worktree $conflicted
                    Invoke-FluentDiffThreeAction '覆盖并保存' -Dialog
                }
                if (!$app.WaitForExit(15000)) { throw 'Mergetool failed to exit.' }
                if ($null -eq $app.ExitCode -or ($app.ExitCode -ne 0) -ne $cancel) { throw "Unexpected mergetool exit $($app.ExitCode)" }
                if (!$driver.WaitForExit(20000)) { throw 'Git failed to return after mergetool exit.' }
                if (($driver.ExitCode -ne 0) -ne $cancel) { throw "Unexpected Git exit. $($log.Result) $($errors.Result)" }
                Write-Host "cancel=$cancel FluentDiff=$($app.ExitCode) git=$($driver.ExitCode)"
            }
            finally { Stop-FluentDiffThree }
        }
        finally {
            if (!$driver.HasExited -and !$driver.WaitForExit(4000)) { $driver.Kill() }
            $driver.Dispose()
        }
        if ($cancel) {
            Assert-FluentDiffBytes $worktree $conflicted
            if ((Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)) -cne $index) {
                throw 'Git changed the unresolved index after cancellation.'
            }
        } else {
            Assert-FluentDiffResolved $worktree $ours
            if ((Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)) -or
                (Invoke-FluentDiffGit @('show', (':' + $relative))) -cne $ours) {
                throw 'Git did not stage the exact resolved text.'
            }
        }
    }
    Write-Host 'PASS git mergetool: cancellation preserves conflict, confirmation stages local and automatic changes'
}

# A real, local Git conflict. Reverse the roles of the automatic edit so
# choosing local yields a result different from each individual input.
$git = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$repo = Join-Path $runDir 'git fixture'
[void](New-Item -Path $repo -ItemType Directory -ErrorAction Stop)
$relative = if ($GitToolOnly) { 'config merge.txt' } else { 'config.txt' }
$worktree = Join-Path $repo $relative
[void](Invoke-FluentDiffGit @('init', '--initial-branch=local'))
if (!(Test-Path -LiteralPath (Join-Path $repo '.git') -PathType Container)) { throw 'Test Git repository was not initialized.' }
[IO.File]::WriteAllText($worktree, $original, $utf8)
[void](Invoke-FluentDiffGit @('add', '--', $relative))
[void](Invoke-FluentDiffGit @('commit', '-m', 'base'))
[void](Invoke-FluentDiffGit @('checkout', '-b', 'incoming'))
[IO.File]::WriteAllText($worktree, $merged, $utf8)
[void](Invoke-FluentDiffGit @('commit', '-am', 'incoming'))
[void](Invoke-FluentDiffGit @('checkout', 'local'))
[IO.File]::WriteAllText($worktree, (Get-FluentDiffSource 'local' 'off'), $utf8)
[void](Invoke-FluentDiffGit @('commit', '-am', 'local'))
[void](Invoke-FluentDiffGit @('merge', '--no-edit', 'incoming') -ExpectedExit 1)
$index = Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)
if ([regex]::Matches($index, ('(?m)^100644 [0-9a-f]+ [123]\t' + [regex]::Escape($relative))).Count -ne 3) {
    throw "Expected three unmerged stages. Found: $index"
}
$conflicted = [IO.File]::ReadAllText($worktree, $utf8)
if ($conflicted -notmatch '(?m)^<<<<<<<') { throw 'No Git conflict marker in test worktree.' }

if ($GitToolOnly) { Test-FluentDiffGitTool; return }

$app = Start-FluentDiffThree @('--git', $repo, $relative)
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffThreeStatus $pending
    Invoke-FluentDiffThreeAction '采用本地'
    Wait-FluentDiffThreeStatus $resolved
    Invoke-FluentDiffThreeAction '保存结果'
    [void](Wait-FluentDiffThreeControl -Name '覆盖并保存' -Dialog)
    Assert-FluentDiffBytes $worktree $conflicted
    Invoke-FluentDiffThreeAction '覆盖并保存' -Dialog
    Wait-FluentDiffThreeStatus '已保存'
    Assert-FluentDiffResolved $worktree $ours
    if ((Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)) -cne $index) {
        throw 'Saving the Git result staged it without permission.'
    }
    Save-FluentDiffThreeWindow '34-git-saved'
    Invoke-FluentDiffThreeAction '暂存解决结果'
    [void](Wait-FluentDiffThreeControl -Name '确认暂存' -Dialog)
    if ((Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)) -cne $index) {
        throw 'The index changed before staging confirmation.'
    }
    Invoke-FluentDiffThreeAction '确认暂存' -Dialog
    Wait-FluentDiffThreeStatus '已暂存'
    if ((Invoke-FluentDiffGit @('ls-files', '-u', '--', $relative)) -or
        (Invoke-FluentDiffGit @('show', (':' + $relative))) -cne $ours) {
        throw 'Git index does not contain the resolved result.'
    }
    Assert-FluentDiffResolved $worktree $ours
    Save-FluentDiffThreeWindow '35-git-staged'
    Write-Host 'PASS --git: conflict, explicit save, independent confirmation and verified staged bytes'
}
finally { Stop-FluentDiffThree }
