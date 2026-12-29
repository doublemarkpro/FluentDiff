#requires -Version 5.1
# Windows PowerShell UI Automation for streamed binary / text views.
# All source pairs and output files are local to the workspace smoke-test folder.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string] $Exe)
. (Join-Path $PSScriptRoot 'Workspace.ps1') -Exe $Exe -HelpersOnly

function Wait-FluentDiffStreamText {
    param([string] $Id, [string] $Expected)
    $property = if ($Id) { [Windows.Automation.AutomationElement]::AutomationIdProperty }
                else { [Windows.Automation.AutomationElement]::NameProperty }
    $value = if ($Id) { $Id } else { $Expected }
    $condition = [Windows.Automation.PropertyCondition]::new($property, $value)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    do {
        if ($app.HasExited -or ![FluentDiffWorkspaceSmoke.Native]::IsOwner($window, $app.Id)) {
            throw 'FluentDiff closed while checking a stream view.'
        }
        try {
            $root = [Windows.Automation.AutomationElement]::FromHandle($window)
            $item = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($item -and $item.Current.ProcessId -eq $app.Id -and !$item.Current.IsOffscreen) {
                $last = $item.Current.Name
                if (!$Id -or $last -match $Expected) {
                    Write-Host $last
                    return
                }
            }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 20)
    Save-FluentDiffWorkspaceWindow 'stream-timeout'
    throw "Expected $Id $Expected, last value $last."
}

function Confirm-FluentDiffStreamOffset([string] $Hex) {
    Wait-FluentDiffStreamText 'EngineeringDetail' ('^偏移\s+0x' + $Hex + '(\s|$)')
    # The export action is re-enabled after async paging has finished.
    [void](Wait-FluentDiffWorkspaceControl -Name '导出报告')
    $app.Refresh()
    if (!$app.Responding) { throw 'Stream view stopped responding.' }
}

function New-FluentDiffStreamPair {
    param([string] $Extension, [byte[]] $Pattern)
    $paths = @()
    foreach ($version in '1.8','1.9') {
        $path = Join-Path $runDir "Sensor-$version.$Extension"
        $writer = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            # Fill in bounded pieces. The test needs neither sparse-file privileges
            # nor a managed byte array as large as the input.
            $block = [byte[]]::new($Pattern.Length * 256)
            for ($i = 0; $i -lt $block.Length; $i += $Pattern.Length) {
                $Pattern.CopyTo($block, $i)
            }
            $length = 0x2204000
            while ($writer.Position -lt $length) {
                $writer.Write($block, 0, [Math]::Min([long]$block.Length, $length - $writer.Position))
            }
        } finally { $writer.Dispose() }
        $paths += $path
    }
    return $paths
}

function New-FluentDiffLogExcerpt([bool] $Newer) {
    $rows = @(
        'INFO  Boot sequence started',
        'INFO  UART enabled',
        'INFO  ADC channels ready',
        'DATA  VREF        3300 mV',
        'DATA  TEMP         +24 C',
        'DATA  RATE         200 Hz',
        'DATA  GAIN           2 x',
        'DATA  THRESHOLD     85 C',
        'INFO  DMA enabled',
        'DATA  TIMEOUT       30 ms',
        'INFO  CRC OK',
        'INFO  Frame committed'
    )
    if ($Newer) {
        $rows[5] = 'DATA  RATE         500 Hz'
        $rows[6] = 'DATA  GAIN           4 x'
        $rows[9] = 'DATA  TIMEOUT       50 ms'
    }
    # Twelve 40-byte lines in one 480-byte preview window.
    $lines = for ($i = 0; $i -lt $rows.Length; $i++) {
        ('08:15:{0:00}  {1}' -f $i, $rows[$i]).PadRight(38) + [Environment]::NewLine
    }
    $data = $utf8.GetBytes(($lines -join ''))
    if ($data.Length -ne 480) { throw 'Log fixture alignment failed.' }
    return ,$data
}

function Confirm-FluentDiffStreamInputs([string[]] $Pair, [string[]] $Before) {
    $after = (Get-FileHash -LiteralPath $Pair).Hash
    if (Compare-Object $Before $after) { throw 'Input files were modified.' }
    # Remove just the two generated files on success. Keep reports and captures.
    foreach ($path in $Pair) {
        if ([IO.Path]::GetDirectoryName($path) -cne $runDir) { throw 'Unexpected fixture path.' }
        Remove-Item -LiteralPath $path
    }
}

$pattern = [byte[]](0..255)
$pair = New-FluentDiffStreamPair 'bin' $pattern
$writer = [IO.File]::OpenWrite($pair[1])
try {
    $writer.Position = 0x10
    $writer.Write([byte[]](0xca,0xfe,0xff), 0, 3)
    $writer.Position = 0x2200000
    $writer.Write([byte[]](0x46,0x4c,0x55,0x45,0x4e,0x54,0x30,0x39), 0, 8)
    $writer.Position = 0x2200080
    $writer.Write([byte[]](0xde,0xad,0xbe,0xef), 0, 4)
    $writer.Position = $writer.Length
    $writer.Write([byte[]](0x10,0x20,0x30,0x40), 0, 4)
} finally { $writer.Dispose() }

$before = (Get-FileHash -LiteralPath $pair).Hash
$app = Start-FluentDiffWorkspace $pair[0] $pair[1]
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '^大文件\s+19 个差异字节\s+·\s+4 个区间'
    Confirm-FluentDiffStreamOffset '00000010'
    Invoke-FluentDiffWorkspaceAction '下一处差异 (F8)'
    Confirm-FluentDiffStreamOffset '02200000'
    Save-FluentDiffWorkspaceWindow '90-stream-hex'
    Invoke-FluentDiffWorkspaceAction '上一页'
    Confirm-FluentDiffStreamOffset '021FF000'
    Invoke-FluentDiffWorkspaceAction '下一页'
    Confirm-FluentDiffStreamOffset '02200000'
    Set-FluentDiffField '查找' '0x2200080'
    Invoke-FluentDiffWorkspaceAction '定位'
    Confirm-FluentDiffStreamOffset '02200080'
    Invoke-FluentDiffWorkspaceAction '差异区间'
    [void](Wait-FluentDiffWorkspaceControl -Name '查看内容')
    Confirm-FluentDiffStreamOffset '02200080'
    Save-FluentDiffWorkspaceWindow '91-stream-ranges'
    Invoke-FluentDiffWorkspaceAction '下一处差异 (F8)'
    Confirm-FluentDiffStreamOffset '02204000'
    Invoke-FluentDiffWorkspaceAction '查看内容'
    Wait-FluentDiffStreamText '' 'HEX'
    Confirm-FluentDiffStreamOffset '02204000'
    Invoke-FluentDiffWorkspaceAction '上一处差异 (F7)'
    Confirm-FluentDiffStreamOffset '02200080'
    $report = Join-Path $runDir 'stream-ranges.csv'
    Invoke-FluentDiffWorkspaceAction '导出报告'
    Set-FluentDiffField '报告路径' $report
    Invoke-FluentDiffWorkspaceAction '保存 CSV…' -Dialog
    Wait-FluentDiffWorkspaceStatus '已导出报告'
    $csv = [IO.File]::ReadAllText($report)
    foreach ($address in '0x2200000','0x2200007','0x2200083','0x2204003') {
        if (!$csv.Contains($address)) { throw "Missing streamed interval address $address." }
    }
    $app.Refresh()
    Write-Host "PASS streaming binary views, F7/F8, page and offset jumps, tail and CSV. Peak working set $([Math]::Ceiling($app.PeakWorkingSet64 / 1MB)) MiB"
}
finally { Stop-FluentDiffWorkspace }
Confirm-FluentDiffStreamInputs $pair $before

$pair = New-FluentDiffStreamPair 'log' (New-FluentDiffLogExcerpt $false)
$writer = [IO.File]::OpenWrite($pair[1])
try {
    $start = 480 * [Math]::Ceiling(0x2200000 / 480)
    $writer.Position = $start
    $updated = New-FluentDiffLogExcerpt $true
    $writer.Write($updated, 0, $updated.Length)
} finally { $writer.Dispose() }
$before = (Get-FileHash -LiteralPath $pair).Hash
$app = Start-FluentDiffWorkspace $pair[0] $pair[1]
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '^大文件\s+3 个差异字节\s+·\s+3 个区间'
    Wait-FluentDiffStreamText '' 'UTF-8'
    Wait-FluentDiffStreamText '' '按字节分段 · 片段内行号'
    Confirm-FluentDiffStreamOffset ('{0:X8}' -f [long]($start + 5 * 40 + 29))
    Save-FluentDiffWorkspaceWindow '92-stream-text'
    Invoke-FluentDiffWorkspaceAction '文本片段'
    Wait-FluentDiffStreamText '' 'HEX'
    Invoke-FluentDiffWorkspaceAction '文本片段'
    Wait-FluentDiffStreamText '' 'UTF-8'
    $app.Refresh()
    if (!$app.Responding) { throw 'Log preview stopped responding.' }
    Write-Host 'PASS large log window beyond 32 MiB and text/hex round trip'
}
finally { Stop-FluentDiffWorkspace }
Confirm-FluentDiffStreamInputs $pair $before
