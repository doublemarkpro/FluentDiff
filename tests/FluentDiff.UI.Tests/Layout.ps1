#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string] $Exe)
. (Join-Path $PSScriptRoot 'Workspace.ps1') -Exe $Exe -HelpersOnly

. (Join-Path $PSScriptRoot 'WindowSize.ps1')

function Confirm-FluentDiffRow([string[]] $Labels) {
    $last = $null
    foreach ($label in $Labels) {
        $item=Wait-FluentDiffWorkspaceControl -Name $label
        $rect=$item.Current.BoundingRectangle
        if ($null -ne $last -and ($rect.Left -le $last.Right -or [Math]::Abs($rect.Top-$last.Top) -gt 1 -or [Math]::Abs($rect.Height-$last.Height) -gt 1)) {
            throw "Uneven row or overlap at $label. $last vs $rect"
        }
        $last=$rect
    }
}
$app=Start-FluentDiffWorkspace
try {
    $window=Get-FluentDiffWindow
    $tiles=@('选择文件','选择文件夹','粘贴文本','三方比较','批量比较')
    Confirm-FluentDiffRow $tiles
    Save-FluentDiffWorkspaceWindow '100-home'
    Invoke-FluentDiffWorkspaceAction '快捷键'
    [void](Wait-FluentDiffWorkspaceControl -Name '知道了' -Dialog)
    Save-FluentDiffWorkspaceWindow '101-help'
    Invoke-FluentDiffWorkspaceAction '知道了' -Dialog
    Save-FluentDiffWidth 720 '102-home-small'
    Confirm-FluentDiffRow $tiles
    Confirm-FluentDiffRow @('打开示例','工程示例','图片示例','数据示例','合并示例','三方示例','同步示例')
    Write-Host 'PASS home launchers and sample controls share a baseline without overlap'
    Invoke-FluentDiffWorkspaceAction '打开示例'
    Wait-FluentDiffWorkspaceStatus '14 个文件'
    Save-FluentDiffWorkspaceWindow '103-folder-small'
    Set-FluentDiffField '查找' 'config.h'
    Wait-FluentDiffWorkspaceStatus '1 个文件\s+1 项差异'
    Invoke-FluentDiffWorkspaceAction '重新比较'
    Start-Sleep -Milliseconds 550
    [void](Wait-FluentDiffWorkspaceControl -Name '同步预览')
    Wait-FluentDiffWorkspaceStatus '1 个文件\s+1 项差异'
    if ((Get-FluentDiffField '查找') -cne 'config.h') {throw 'Refresh lost folder filter'}
    Invoke-FluentDiffWorkspaceAction '查看差异'
    Wait-FluentDiffWorkspaceStatus '4 个差异块'
    Save-FluentDiffWorkspaceWindow '104-text-small'
    Save-FluentDiffWidth 920 '105-text-medium'
    Save-FluentDiffWidth 1180 '106-text'
    Write-Host 'PASS folder scope retained after rescan, navigation into text at 3 widths'
}
finally {Stop-FluentDiffWorkspace}

# Opening a pending keyed table should have the same alignment as running the job.
$plan=Join-Path $runDir 'pending.json'
$sample=Join-Path $file.DirectoryName 'Samples\Documents'
$entry=@{left=(Join-Path $sample 'v1.8\Channels.csv');right=(Join-Path $sample 'v1.9\Channels.csv');byKey=$true}
[IO.File]::WriteAllText($plan,(@{version=1;jobs=@($entry)} | ConvertTo-Json -Depth 4),$utf8)
$app=Start-FluentDiffWorkspace '--batch-ui' $plan
try {
    $window=Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '已导入 1 个任务'
    Invoke-FluentDiffWorkspaceAction '查看比较'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 24 项\s+7 项差异'
    Save-FluentDiffWorkspaceWindow '107-keyed-table'
    Write-Host 'PASS byKey preserved when inspecting pending job before batch execution'
}
finally {Stop-FluentDiffWorkspace}
