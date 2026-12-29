#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string] $Exe)
. (Join-Path $PSScriptRoot 'Workspace.ps1') -Exe $Exe -HelpersOnly

if (!('FluentDiffSizeCheck' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class FluentDiffSizeCheck {
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int width,int height,uint flags);
    public static void Resize(IntPtr window, int width) {
        double scale=GetDpiForWindow(window)/96d;
        if (!SetWindowPos(window,IntPtr.Zero,0,0,(int)(width*scale),(int)(715*scale),0x16))
            throw new Exception("Could not resize test window");
    }
}
'@
}
function Save-FluentDiffWidth([int]$Width,[string]$Name) {
    if (![FluentDiffWorkspaceSmoke.Native]::IsOwner($window,$app.Id)) {throw 'Window changed'}
    [FluentDiffSizeCheck]::Resize($window,$Width)
    Start-Sleep -Milliseconds 500
    Save-FluentDiffWorkspaceWindow $Name
}
$app=Start-FluentDiffWorkspace
try {
    $window=Get-FluentDiffWindow
    [void](Wait-FluentDiffWorkspaceControl -Name '批量比较')
    Save-FluentDiffWorkspaceWindow '80-home'
    Invoke-FluentDiffWorkspaceAction '批量比较'
    [void](Wait-FluentDiffWorkspaceControl -Name '使用示例任务')
    Save-FluentDiffWorkspaceWindow '81-empty'
    Invoke-FluentDiffWorkspaceAction '使用示例任务'
    Wait-FluentDiffWorkspaceStatus '11 个任务'
    Invoke-FluentDiffWorkspaceAction '开始批量比较'
    Wait-FluentDiffWorkspaceStatus '^批量完成\s+11 个任务.+0 项错误'
    Save-FluentDiffWorkspaceWindow '82-batch'
    Save-FluentDiffWidth 920 '83-mid'
    Save-FluentDiffWidth 720 '84-narrow'
    Invoke-FluentDiffWorkspaceAction '查看比较'
    Wait-FluentDiffWorkspaceStatus '^表格\s+显示 84 项\s+21 项差异'
    Save-FluentDiffWorkspaceWindow '85-drill'
    Write-Host 'PASS batch examples, 3 window widths and table drill-down'
}
finally {Stop-FluentDiffWorkspace}

# A plan is opened without execution. One inaccessible pair must not skip subsequent jobs.
$plan=Join-Path $runDir '核对清单.json'
[IO.File]::WriteAllText($plan,'{"version":1,"jobs":[{"left":"上版 A.txt","right":"missing.txt"},{"left":"上版 A.txt","right":"新版 B.txt","mode":"text","rules":{"ignoreCase":true}},{"left":"上版 A.txt","right":"新版 B.txt","mode":"bytes"}]}',$utf8)
$app=Start-FluentDiffWorkspace '--batch-ui' $plan
try {
    $window=Get-FluentDiffWindow
    Wait-FluentDiffWorkspaceStatus '已导入 3 个任务'
    Invoke-FluentDiffWorkspaceAction '开始批量比较'
    Wait-FluentDiffWorkspaceStatus '^批量完成\s+3 个任务\s+1 项不同\s+1 项相同\s+1 项错误'
    Save-FluentDiffWorkspaceWindow '86-errors'
    Write-Host 'PASS explicit plan execution, text rules and error isolation'
}
finally {Stop-FluentDiffWorkspace}
