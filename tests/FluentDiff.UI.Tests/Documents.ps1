#requires -Version 5.1
# Exercise only the packaged samples and a private session folder.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string] $Exe)
. (Join-Path $PSScriptRoot 'Workspace.ps1') -Exe $Exe -HelpersOnly

$app = Start-FluentDiffWorkspace
try {
    $window = Get-FluentDiffWindow
    [void](Wait-FluentDiffWorkspaceControl -Name '数据示例')
    Save-FluentDiffWorkspaceWindow '60-home'
    Invoke-FluentDiffWorkspaceAction '数据示例'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 \d+ 项\s+[1-9]\d* 项差异'
    [void](Wait-FluentDiffWorkspaceControl -Name '首列对齐')
    Save-FluentDiffWorkspaceWindow '61-table'
    Invoke-FluentDiffWorkspaceAction '查看详情'
    [void](Wait-FluentDiffWorkspaceControl -Name '关闭' -Dialog)
    Save-FluentDiffWorkspaceWindow '62-item'
    Invoke-FluentDiffWorkspaceAction '关闭' -Dialog
    Invoke-FluentDiffWorkspaceAction 'Channels.csv'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 24 项'
    Invoke-FluentDiffWorkspaceAction '首列对齐'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 24 项\s+7 项差异'
    Invoke-FluentDiffWorkspaceAction '仅看差异'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 7 项\s+7 项差异'
    Save-FluentDiffWorkspaceWindow '63-csv'
    Invoke-FluentDiffWorkspaceAction 'Firmware.zip'
    Wait-FluentDiffWorkspaceStatus '^压缩包\s+显示 13 项'
    Save-FluentDiffWorkspaceWindow '64-archive'
    Invoke-FluentDiffWorkspaceAction '比较文本'
    Wait-FluentDiffWorkspaceStatus '个差异块'
    Save-FluentDiffWorkspaceWindow '65-member'
    Invoke-FluentDiffWorkspaceAction 'Device.json'
    Wait-FluentDiffWorkspaceStatus '^JSON 结构\s+显示 \d+ 项\s+[1-9]\d* 项差异'
    Save-FluentDiffWorkspaceWindow '66-json'
    Set-FluentDiffField '查找' 'baud'
    Wait-FluentDiffWorkspaceStatus '^JSON 结构\s+显示 1 项\s+1 项差异'
    $report = Join-Path $runDir 'only-baud.csv'
    Invoke-FluentDiffWorkspaceAction '导出报告'
    Set-FluentDiffField '报告路径' $report
    Invoke-FluentDiffWorkspaceAction '保存 CSV…' -Dialog
    Wait-FluentDiffWorkspaceStatus '已导出报告'
    $csv = [IO.File]::ReadAllText($report)
    if (!$csv.Contains('baud') -or $csv.Contains('sampling') -or $csv.Contains('115200')) {
        throw 'Unexpected JSON report scope or data.'
    }
    Invoke-FluentDiffWorkspaceAction 'Board.xml'
    Wait-FluentDiffWorkspaceStatus '^XML 结构\s+显示 \d+ 项\s+[1-9]\d* 项差异'
    Save-FluentDiffWorkspaceWindow '67-xml'
    Invoke-FluentDiffWorkspaceAction '比较会话'
    Invoke-FluentDiffWorkspaceAction '保存会话' -Dialog
    Set-FluentDiffField '会话名称' 'Data comparison'
    Invoke-FluentDiffWorkspaceAction '确认保存' -Dialog
    Write-Host 'PASS five data formats, first-column matching, member text, filtered report'
}
finally { Stop-FluentDiffWorkspace }

$app = Start-FluentDiffWorkspace
try {
    $window = Get-FluentDiffWindow
    Invoke-FluentDiffWorkspaceAction '比较会话'
    Invoke-FluentDiffWorkspaceAction '恢复会话' -Dialog
    Wait-FluentDiffWorkspaceStatus '^XML 结构\s+显示 \d+ 项'
    Invoke-FluentDiffWorkspaceAction 'Channels.csv'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 7 项\s+7 项差异'
    Invoke-FluentDiffWorkspaceAction 'Device.json'
    Wait-FluentDiffWorkspaceStatus '^JSON 结构\s+显示 1 项\s+1 项差异'
    if ((Get-FluentDiffField '查找') -cne 'baud') { throw 'Search was not restored.' }
    Write-Host 'PASS document session restart, active tab, table options and JSON search'
}
finally { Stop-FluentDiffWorkspace }

# Simulate a workbook losing the sheet selected at save time. Its report must not widen.
$library = Join-Path $homeDir 'workspace.json'
$state = [IO.File]::ReadAllText($library) | ConvertFrom-Json
if ($state.Sessions[0].Tabs.Count -ne 5) { throw 'Archive preview should not persist as a file.' }
$state.Sessions[0].Active = 0
$state.Sessions[0].Tabs[0].Sheet = 'Missing sheet'
[IO.File]::WriteAllText($library, ($state | ConvertTo-Json -Depth 12), $utf8)
$app = Start-FluentDiffWorkspace
try {
    $window = Get-FluentDiffWindow
    Invoke-FluentDiffWorkspaceAction '比较会话'
    Invoke-FluentDiffWorkspaceAction '恢复会话' -Dialog
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 0 项\s+0 项差异'
    Save-FluentDiffWorkspaceWindow '68-missing'
    Write-Host 'PASS missing sheet kept a closed scope'
}
finally { Stop-FluentDiffWorkspace }

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
function New-FluentDiffLineSample([string] $Name, [string] $Ending) {
    $path = Join-Path $runDir $Name
    $zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $stream = $zip.CreateEntry('config.h').Open()
        try {
            $data = $utf8.GetBytes("#define RATE 50${Ending}int x;")
            $stream.Write($data,0,$data.Length)
        } finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
    return $path
}
$app = Start-FluentDiffWorkspace (New-FluentDiffLineSample 'lf.zip' "`n") (New-FluentDiffLineSample 'crlf.zip' "`r`n")
try {
    $window = Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '^压缩包\s+显示 1 项\s+1 项差异'
    Invoke-FluentDiffWorkspaceAction '比较文本'
    Wait-FluentDiffWorkspaceStatus '1\s+个差异块'
    Invoke-FluentDiffWorkspaceAction '重新比较'
    Wait-FluentDiffWorkspaceStatus '1\s+个差异块'
    Write-Host 'PASS member line endings preserved during preview and reload'
}
finally { Stop-FluentDiffWorkspace }
