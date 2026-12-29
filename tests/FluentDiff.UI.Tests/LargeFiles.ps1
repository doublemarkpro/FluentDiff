# Windows PowerShell 5.1. Exercise the packaged app with real files and two cross-page jumps.
param([Parameter(Mandatory=$true)][string]$Exe)
$Exe=(Get-Item -LiteralPath $Exe -ErrorAction Stop).FullName
if([IO.Path]::GetFileName($Exe) -ne 'FluentDiff.exe'){throw 'Expected FluentDiff.exe'}
$rootDir=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts\ui-tests\large'))
[void][IO.Directory]::CreateDirectory($rootDir)
$lines=[string[]]::new(100000)
for($n=0;$n -lt $lines.Length;$n++){$lines[$n]="传感器 sample $n"}
[IO.File]::WriteAllLines("$rootDir\左侧日志.txt",$lines)
$lines[140]='changed 1';$lines[5000]='changed 2';$lines[90010]='changed 3'
[IO.File]::WriteAllLines("$rootDir\右侧日志.txt",$lines)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName WindowsBase, UIAutomationTypes, UIAutomationClient
function Check-Launch([string]$pair,[string]$expected,[switch]$large,[switch]$binary){
    $si=New-Object Diagnostics.ProcessStartInfo
    $si.FileName=$Exe
    $si.UseShellExecute=$false
    $si.WorkingDirectory=if($large -or $binary){$rootDir}else{[IO.Path]::GetDirectoryName($Exe)}
    $si.Arguments=$pair
    $p=[Diagnostics.Process]::Start($si)
    try{
       for($i=0;$i -lt 45;$i++){
         Start-Sleep -Milliseconds 220
         $p.Refresh()
         if($p.HasExited){throw "app exit $($p.ExitCode)"}
         if($p.MainWindowHandle -eq [IntPtr]::Zero){continue}
         $root=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
         $condition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'Status')
         $item=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
         if($null -ne $item){ $label=$item.Current.Name; if ($label -match $expected){break} }
       }
       Write-Output "$pair -> $label"
       if ($label -notmatch $expected){throw 'status mismatch'}
       if($binary){
        $next=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'下一处差异 (F8)')
        $b=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$next)
        $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 650
        $probe=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'000FFFF0')
        $line=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$probe)
        if($null -eq $line -or $line.Current.IsOffscreen){throw 'The final binary line is not visible'}
        Write-Host 'Binary cross-page navigation passed.'
       }
       if($large){
        $next=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'下一处差异 (F8)')
        $b=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$next)
        $button=$b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        $button.Invoke();Start-Sleep -Milliseconds 350
        $button.Invoke();Start-Sleep -Milliseconds 500
        $change=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'ChangeInfo'))
        Write-Output $change.Current.Name
        $probe=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'changed 3')
        $line=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$probe)
        if($null -eq $line -or $line.Current.IsOffscreen){throw 'The destination line is not visible'}
        $p.Refresh()
        Write-Host ('Peak working set {0:N0} MiB' -f ($p.PeakWorkingSet64/1MB))
        if($change.Current.Name -notmatch '90011'){throw 'navigation failed'}
       }
    }finally{
      if(!$p.HasExited){[void]$p.CloseMainWindow();if(!$p.WaitForExit(3000)){$p.Kill()}}
    }
}
Check-Launch '左侧日志.txt 右侧日志.txt' '3 个差异块' -large
Check-Launch 'Samples\Sensor_v1.8\Objects\main.o Samples\Sensor_v1.9\Objects\main.o' '原始字节不同'
$raw=[byte[]]::new(1MB)
[IO.File]::WriteAllBytes("$rootDir\before.raw",$raw)
$raw[14]=3;$raw[$raw.Length-1]=255
[IO.File]::WriteAllBytes("$rootDir\after.raw",$raw)
Check-Launch 'before.raw after.raw' '原始字节不同　2 个差异字节 · 2 个区间' -binary
