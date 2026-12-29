#requires -Version 5.1
<#
powershell.exe -NoProfile -File .\tests\Updater\UpgradeUI.ps1 -Archive .\artifacts\release-0.8.0\FluentDiff-lite-x64.zip -ReleaseDirectory .\artifacts\release-0.9.0
Repeat with FluentDiff-win-x64.zip. GitHub's latest release must be v0.9.0.
Keep the signed v0.8.0 updates.json and updates.sig next to the source ZIP.
-Offline validates the old ZIP, isolated fixture and observer without launching an app.
With -Offline -ReleaseDirectory it also validates published delta metadata and archive.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Archive,
    [string] $ReleaseDirectory,
    [switch] $Offline
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
Add-Type -AssemblyName System.IO.Compression.FileSystem, System.IO.Compression

function Read-FluentDiffManifest {
    param([string] $Directory, [string] $Version)
    $bytes = [IO.File]::ReadAllBytes((Join-Path $Directory 'updates.json'))
    $signature = [IO.File]::ReadAllBytes((Join-Path $Directory 'updates.sig'))
    if (!$bytes.Length -or $bytes.Length -gt 2MB -or $signature.Length -ne 64) { throw "Invalid manifest size: $Directory" }
    # Pinned v0.8.0 SubjectPublicKeyInfo. Windows PowerShell uses CNG's ECS1
    # public blob format (P-256 header followed by the two 32-byte coordinates).
    $spki = [Convert]::FromBase64String('MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEUioAaucpzF9devB6nha9yvZle6zSvVCOGLYQ9P86EgGBai2bqztMnLXJb/Rf//91K9i1JQneucrjQW8k42exrw==')
    [byte[]]$blob = @(69,67,83,49,32,0,0,0) + $spki[27..90]
    $key = [Security.Cryptography.CngKey]::Import($blob, [Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
    try {
        $verifier = [Security.Cryptography.ECDsaCng]::new($key)
        try {
            $verifier.HashAlgorithm = [Security.Cryptography.CngAlgorithm]::Sha256
            if (!$verifier.VerifyData($bytes, $signature)) { throw "Signature rejected by the v0.8.0 public key: $Directory" }
        }
        finally { $verifier.Dispose() }
    }
    finally { $key.Dispose() }
    $manifest = $utf8.GetString($bytes) | ConvertFrom-Json
    if ($manifest.version -cne $Version -or $manifest.schema -ne 1 -or $manifest.packages.Count -ne 2) {
        throw "Expected a signed dual-edition v$Version manifest."
    }
    return $manifest
}

function Assert-FluentDiffHash {
    param([string] $Path, $Entry)
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $item.Length -ne $Entry.size -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Entry.sha256) {
        throw "Size or SHA-256 mismatch: $Path"
    }
}

function Assert-FluentDiffVersion {
    param([string] $Path, [string] $Version)
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if (('{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart) -cne $Version) {
        throw "Unexpected executable version $($info.FileVersion), expected $Version."
    }
}

function Assert-FluentDiffInstallation {
    param($Package, [switch] $AfterUpdate)
    $newNames = @{}
    foreach ($entry in $Package.files) {
        $name = $entry.name
        if ($newNames.ContainsKey($name) -or $name -match '[\\:*?"<>|\x00-\x1f]|(^|/)(\.{0,2})(/|$)|[ .](/|$)') {
            throw "Unexpected or duplicate signed file name: $name"
        }
        $newNames[$name] = $true
        # The installer adds missing samples but leaves existing examples untouched.
        if ($AfterUpdate -and $name -like 'Samples/*' -and $originals.ContainsKey($name)) { continue }
        Assert-FluentDiffHash (Join-Path $install $name) $entry
    }
    if (!$AfterUpdate) { return }
    foreach ($entry in $originals.Values) {
        if ($entry.name -like 'Samples/*' -and !$personal.ContainsKey($entry.name)) {
            Assert-FluentDiffHash (Join-Path $install $entry.name) $entry
        }
    }
    foreach ($name in $personal.Keys) {
        $path = Join-Path $install $name
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $personal[$name]) {
            throw "User bytes changed: $path"
        }
    }
    foreach ($removed in $Package.delta.removed) {
        if ($removed.name -notlike 'Samples/*' -and $originals.ContainsKey($removed.name) -and
            (Test-Path -LiteralPath (Join-Path $install $removed.name))) { throw "Obsolete file survived: $($removed.name)" }
    }
}

$zip = Get-Item -LiteralPath $Archive
if ($zip.PSIsContainer -or $zip.Extension -ine '.zip') { throw 'Provide one original v0.8.0 ZIP.' }
$before = Read-FluentDiffManifest $zip.DirectoryName '0.8.0'
$hash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash
$old = @($before.packages | Where-Object { $_.full.sha256 -ieq $hash -and $_.full.size -eq $zip.Length })
if ($old.Count -ne 1 -or $old[0].id -cnotin 'FluentDiff-lite-x64','FluentDiff-win-x64') {
    throw 'Archive is not an authenticated v0.8.0 release package.'
}
$old = $old[0]
$edition = $old.id
$originals = @{}
foreach ($entry in $old.files) { $originals.Add($entry.name, $entry) }
$editedSample = 'Samples/Sensor_v1.8/Core/main.c'
if (!$Offline -or $ReleaseDirectory) {
    if (!$ReleaseDirectory) { $ReleaseDirectory = Join-Path $PSScriptRoot '..\..\artifacts\release-0.9.0' }
    $releaseDir = (Get-Item -LiteralPath $ReleaseDirectory).FullName
    $after = Read-FluentDiffManifest $releaseDir '0.9.0'
    $next = @($after.packages | Where-Object { $_.id -ceq $edition })
    if ($next.Count -ne 1 -or !$next[0].delta) { throw "No v0.9.0 delta for $edition." }
    $next = $next[0]
    $patch = $next.delta
    if ($patch.from -cne '0.8.0' -or $patch.name -cne "$edition-from-0.8.0.zip" -or
        $next.full.name -cne "$edition.zip" -or $patch.size -le 0 -or $patch.size -ge $next.full.size) {
        throw 'The v0.8.0 client cannot select this delta.'
    }
    $deltaPath = Join-Path $releaseDir $patch.name
    Assert-FluentDiffHash $deltaPath $patch
    $delta = [IO.Compression.ZipFile]::OpenRead($deltaPath)
    try {
        foreach ($entry in $next.files) {
            if (($entry.name -like 'Samples/*' -or !$originals.ContainsKey($entry.name) -or
                    $originals[$entry.name].sha256 -ine $entry.sha256) -and !$delta.GetEntry($entry.name)) {
                throw "Delta is missing a required file or editable sample: $($entry.name)"
            }
        }
    }
    finally { $delta.Dispose() }
    $sizeText = if ($patch.size -lt 1MB) { '{0:0.#} KiB' -f ($patch.size / 1KB) } else { '{0:0.0} MiB' -f ($patch.size / 1MB) }
    Write-Host "Verified signed $edition delta $($patch.name), $sizeText, $($patch.size) bytes"
}

$target = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests'))
[void][IO.Directory]::CreateDirectory($target)
$runDir = Join-Path $target ('upgrade-' + [Guid]::NewGuid().ToString('N').Substring(0,16))
[void](New-Item -Path $runDir -ItemType Directory -ErrorAction Stop)
Write-Host "Upgrade fixture and captures: $runDir"
$install = Join-Path $runDir $edition
# Extract from the authenticated bytes. Hold the original ZIP open with
# write/delete sharing disabled across the final hash check and extraction.
$locked = [IO.File]::OpenRead($zip.FullName)
try {
    Assert-FluentDiffHash $zip.FullName $old.full
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $runDir)
}
finally { $locked.Dispose() }
$file = Get-Item -LiteralPath (Join-Path $install 'FluentDiff.exe')
Assert-FluentDiffVersion $file.FullName '0.8.0'
Assert-FluentDiffInstallation $old
$personal = @{}
$marker = [Guid]::NewGuid().ToString('N')
foreach ($name in $editedSample, 'Samples/local-notes.txt', 'personal.txt') {
    $path = Join-Path $install $name
    if ($name -ceq $editedSample) { [IO.File]::AppendAllText($path, ([Environment]::NewLine + "// $marker"), $utf8) }
    else {
        if (Test-Path -LiteralPath $path) { throw "Unexpected fixture collision: $name" }
        [IO.File]::WriteAllText($path, "QA user data $marker", $utf8)
    }
    $personal.Add($name, (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)
}

Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient, System.Drawing
if (-not ('FluentDiffUpgradeSmoke.Native' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing.dll -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace FluentDiffUpgradeSmoke
{
    // FileSystemWatcher callbacks run on .NET pool threads, not the UIA
    // polling loop. Record the archive and stage even on a very fast LAN.
    public sealed class Trace : IDisposable
    {
        private readonly System.IO.FileSystemWatcher watcher;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> seen =
            new System.Collections.Concurrent.ConcurrentQueue<string>();
        public string[] Evidence { get { return seen.ToArray(); } }
        public Trace(string path)
        {
            watcher = new System.IO.FileSystemWatcher(path);
            watcher.IncludeSubdirectories = true;
            watcher.NotifyFilter = System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.DirectoryName;
            watcher.InternalBufferSize = 65536;
            watcher.Created += (s,e) => Record(e.Name);
            watcher.Renamed += (s,e) => Record(e.Name);
            watcher.Error += (s,e) => seen.Enqueue("ERROR " + e.GetException().Message);
            watcher.EnableRaisingEvents = true;
        }
        private void Record(string relative)
        {
            string path = relative.Replace('\\','/');
            if (!path.StartsWith(".fluentdiff-update-",StringComparison.OrdinalIgnoreCase)) return;
            var parts = path.Split('/');
            if (parts.Length <= 2 || (parts.Length == 3 && parts[2] == "FluentDiff.exe"))
                seen.Enqueue(path);
        }
        public void Dispose() { watcher.Dispose(); }
    }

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
        if ([FluentDiffUpgradeSmoke.Native]::IsOwner($handle, $app.Id)) { return $handle }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 25)
    throw "No window for the launched FluentDiff process ($($app.Id))."
}

function Save-FluentDiffUpdateWindow {
    param([string] $Name)
    Start-Sleep -Milliseconds 300
    if ($app.HasExited) { throw "The update app closed before capture $Name." }
    [FluentDiffUpgradeSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$Name.png"))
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
        if ($app.HasExited -or ![FluentDiffUpgradeSmoke.Native]::IsOwner($window, $app.Id)) {
            throw "The launched app closed while waiting for $Name $Id."
        }
        try {
            $app.Refresh()
            $threads = [uint32[]]@($app.Threads | ForEach-Object { $_.Id })
            $handles = @($window) + [FluentDiffUpgradeSmoke.Native]::OtherWindows($window, $app.Id, $threads)
            foreach ($handle in $handles) {
                if (![FluentDiffUpgradeSmoke.Native]::IsOwner($handle, $app.Id)) { continue }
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
    param([ValidateSet('检查更新','下载并重启','完成')] [string] $Name, [string] $Id)
    $button = Wait-FluentDiffUpdateControl -Name $Name -Id $Id -Button
    if ($button.Current.ProcessId -ne $app.Id -or $button.Current.Name -ne $Name) {
        throw 'The button changed before invocation.'
    }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Assert-FluentDiffTrace {
    param([string[]] $Evidence, [string] $Work)
    if ($Evidence -match '^ERROR ') { throw "Incomplete filesystem trace: $Evidence" }
    foreach ($path in "$Work/$edition-from-0.8.0.zip","$Work/delta","$Work/delta/FluentDiff.exe") {
        if ($Evidence -cnotcontains $path) { throw "Missing delta evidence: $path" }
    }
    if ($Evidence -match '/full($|/)' -or $Evidence -match ('/' + [regex]::Escape("$edition.zip") + '$')) {
        throw 'Detected a full archive or full staging directory.'
    }
}

if ($Offline) {
    # Exercise the observation and rejection branches in a separate fixture.
    # Neither the updater nor a network process is started in this mode.
    Assert-FluentDiffInstallation @{ files = $old.files; delta = @{ removed = @() } } -AfterUpdate
    $root = Join-Path $runDir 'watcher-fixture'
    [void][IO.Directory]::CreateDirectory($root)
    $watch = [FluentDiffUpgradeSmoke.Trace]::new($root)
    try {
        $id = '.fluentdiff-update-' + $marker
        $dir = Join-Path $root $id
        [void][IO.Directory]::CreateDirectory($dir)
        [IO.File]::WriteAllText((Join-Path $dir "$edition-from-0.8.0.zip"), '')
        [void][IO.Directory]::CreateDirectory((Join-Path $dir 'delta'))
        [IO.File]::WriteAllText((Join-Path $dir 'delta\FluentDiff.exe'), '')
        Start-Sleep -Milliseconds 400
        Assert-FluentDiffTrace $watch.Evidence $id
        [IO.File]::WriteAllText((Join-Path $dir "$edition.zip"), '')
        Start-Sleep -Milliseconds 400
        try { Assert-FluentDiffTrace $watch.Evidence $id; throw 'A full fallback escaped detection.' }
        catch { if ($_.Exception.Message -notlike 'Detected a full archive*') { throw } }
        Write-Host "PASS offline fixture: $edition, $($originals.Count) verified source files and delta observer"
    }
    finally { $watch.Dispose() }
    return
}

function Watch-FluentDiffDownload {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Headline')
    while (!$app.WaitForExit(85)) {
        if ($deadline.Elapsed.TotalMinutes -ge 12) { throw 'Timed out after 12 minutes downloading or preparing the update.' }
        if (![FluentDiffUpgradeSmoke.Native]::IsOwner($window, $app.Id)) { continue }
        try {
            $root = [Windows.Automation.AutomationElement]::FromHandle($window)
            if (!$root -or $root.Current.ProcessId -ne $app.Id) { continue }
            $heading = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if (!$heading -or $heading.Current.ProcessId -ne $app.Id -or $heading.Current.IsOffscreen) { continue }
            $now = $heading.Current.Name
            if (!$now -or $now -eq $last) { continue }
            $last = $now
            Write-Host "$($deadline.Elapsed.ToString('mm\:ss')) $now"
            $phase = switch ($now) {
                '正在下载增量包' { '42-download' }
                '正在下载完整包' { '42-full-fallback' }
                '正在校验文件' { '43-verify' }
                '正在准备重启' { '44-restart' }
                '更新未完成' { 'error' }
            }
            if ($phase) {
                [FluentDiffUpgradeSmoke.Native]::Capture($window, $app.Id, (Join-Path $runDir "$phase.png"))
            }
            if ($now -eq '更新未完成') {
                $failure = (Wait-FluentDiffUpdateControl -Id 'Detail' -Pattern '\S').Current.Name
                throw "Update failed: $failure"
            }
        }
        catch [Windows.Automation.ElementNotAvailableException] { }
        catch { if (!$app.HasExited -and [FluentDiffUpgradeSmoke.Native]::IsOwner($window, $app.Id)) { throw } }
    }
}

function Find-FluentDiffRestart {
    param([int] $Previous)
    $filter = "ExecutablePath = '" + $file.FullName.Replace('\','\\').Replace("'","\'") + "'"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $children = @(Get-CimInstance -ClassName Win32_Process -Filter $filter -Property ProcessId,ParentProcessId,CommandLine |
            Where-Object { $_.ProcessId -ne $Previous })
        if ($children.Count -eq 1) {
            $child = $children[0]
            if ($child.CommandLine -notmatch '\s"?(--update-started|--update-restored)"?\s+"?(\.fluentdiff-update-[a-f0-9]{32})"?\s+"?(\d+)"?\s*$' -or
                $child.ParentProcessId -ne [int]$Matches[3]) { throw 'Unexpected launch arguments or parent PID in the isolated workspace.' }
            return [pscustomobject]@{
                Id = $child.ProcessId; Flag = $Matches[1]; Work = $Matches[2]
                Worker = $child.ParentProcessId; Command = $child.CommandLine
            }
        }
        if ($children.Count -gt 1) { throw 'Ambiguous restart in the isolated fixture.' }
        Start-Sleep -Milliseconds 220
    } while ($timer.Elapsed.TotalSeconds -lt 120)
    throw 'The updated app did not restart from the same installation.'
}

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $file.FullName
$start.WorkingDirectory = $install
$start.UseShellExecute = $false
$start.EnvironmentVariables['FLUENTDIFF_DISABLE_RECENT'] = '1'
$start.EnvironmentVariables['FLUENTDIFF_SYNC_HOME'] = Join-Path $runDir 'state'
$start.EnvironmentVariables['FLUENTDIFF_WORKSPACE_HOME'] = Join-Path $runDir 'workspace'
$watch = [FluentDiffUpgradeSmoke.Trace]::new($install)
$app = $null
try {
    $app = [Diagnostics.Process]::Start($start)
    $oldId = $app.Id
    $window = Get-FluentDiffWindow
    [void](Wait-FluentDiffUpdateControl -Name '检查更新' -Button)
    Save-FluentDiffUpdateWindow '40-before'
    Invoke-FluentDiffUpdateAction '检查更新'
    $result = (Wait-FluentDiffUpdateControl -Id 'Headline' -Pattern '^(已是最新版本|发现新版本|更新未完成)$').Current.Name
    $detail = (Wait-FluentDiffUpdateControl -Id 'Detail' -Pattern '\S').Current.Name
    Save-FluentDiffUpdateWindow '41-available'
    if ($result -ne '发现新版本' -or $detail -notmatch '^v0\.8\.0\s+→\s+v0\.9\.0$') { throw "Unexpected check: $result $detail" }
    $badge = (Wait-FluentDiffUpdateControl -Id 'Package' -Pattern '\S').Current.Name
    if (($badge.Replace(',','.') -replace '\s+', ' ') -cne ('增量包 ' + $sizeText.Replace(',','.'))) {
        throw "Expected delta badge $sizeText, found $badge."
    }
    Write-Host "$detail $badge"
    Invoke-FluentDiffUpdateAction '下载并重启' 'Action'
    Watch-FluentDiffDownload
    $restart = Find-FluentDiffRestart $oldId
    $restarted = [Diagnostics.Process]::GetProcessById($restart.Id)
    if ($restarted.MainModule.FileName -ine $file.FullName) { $restarted.Dispose(); throw 'The restarted process path changed.' }
    $app.Dispose()
    $app = $restarted
    $identity = @("Original PID $oldId", "Helper PID $($restart.Worker)", "Restart PID $($restart.Id)", $restart.Command)
    [IO.File]::WriteAllLines((Join-Path $runDir 'restart.txt'), $identity, $utf8)
    $window = Get-FluentDiffWindow
    $outcome = (Wait-FluentDiffUpdateControl -Id 'Headline' -Pattern '^(更新完成|更新未完成)$').Current.Name
    $message = (Wait-FluentDiffUpdateControl -Id 'Detail' -Pattern '\S').Current.Name
    Save-FluentDiffUpdateWindow '45-result'
    if ($restart.Flag -ne '--update-started' -or $outcome -ne '更新完成' -or $message -notmatch 'v0\.9\.0(?![.\d])') {
        throw "Restart did not confirm the upgrade: $outcome $message"
    }
    Invoke-FluentDiffUpdateAction '完成' 'Action'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (Get-ChildItem -LiteralPath $install -Filter '.fluentdiff-update-*' -Force) {
        if ($timer.Elapsed.TotalSeconds -gt 80) { throw 'An update workspace or retained backup survived successful startup.' }
        Start-Sleep -Milliseconds 250
    }
    Assert-FluentDiffVersion $file.FullName '0.9.0'
    Assert-FluentDiffInstallation $next -AfterUpdate
    Assert-FluentDiffTrace $watch.Evidence $restart.Work
    [void](Wait-FluentDiffUpdateControl -Name '检查更新' -Button)
    Save-FluentDiffUpdateWindow '46-updated'
    Write-Host "PASS $edition 0.8.0 -> 0.9.0 via $($patch.name); verified restart, payload, personal files and cleanup."
}
finally {
    try {
        $watch.Dispose()
        [IO.File]::WriteAllLines((Join-Path $runDir 'filesystem.txt'), $watch.Evidence, $utf8)
    }
    finally {
        if ($app) {
            try {
                if (!$app.HasExited) {
                    [void]$app.CloseMainWindow()
                    if (!$app.WaitForExit(5000)) { $app.Kill(); [void]$app.WaitForExit(3000) }
                }
            }
            finally { $app.Dispose() }
        }
    }
}
