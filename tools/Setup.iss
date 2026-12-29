; Build through Publish.ps1 so the runtime and signed update payload match.
#define AppName "FluentDiff"
#define AppExe "FluentDiff.exe"
#define Site "https://github.com/doublemarkpro/FluentDiff"

[Setup]
AppId=FluentDiff
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=doublemarkpro
AppPublisherURL={#Site}
AppSupportURL={#Site}/issues
AppUpdatesURL={#Site}/releases/latest
VersionInfoVersion={#AppVersion}.0
VersionInfoProductVersion={#AppVersion}
VersionInfoCompany=doublemarkpro
VersionInfoDescription=FluentDiff 安装程序
OutputBaseFilename=FluentDiff-Setup-x64
DefaultDirName={localappdata}\Programs\FluentDiff
DefaultGroupName=FluentDiff
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName=FluentDiff
SetupIconFile={#SourceDir}\Assets\FluentDiff.ico
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=Local\FluentDiff.06B7D21A.Running
SetupMutex=Local\FluentDiff.06B7D21A.Setup
CloseApplications=no
RestartApplications=no
UsePreviousTasks=no
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
ChangesAssociations=no

[Languages]
Name: "zhCN"; MessagesFile: "{#ChineseMessages}"

[Messages]
ReadyLabel1=即将安装 [name]。安装程序将从 Microsoft 下载并安装缺少的运行时，已有组件将直接复用。Windows 可能会请求管理员授权。
SetupAppRunningError=%1 正在运行。%n%n请先保存编辑内容并关闭所有 FluentDiff 窗口，然后点击「确定」继续安装。
UninstallAppRunningError=%1 正在运行。%n%n请先保存编辑内容并关闭所有 FluentDiff 窗口，然后点击「确定」继续卸载。

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; Flags: unchecked

[Files]
Source: "{#Catalog}"; Flags: dontcopy
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "\FluentDiff.*,\Samples\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\Samples\*"; DestDir: "{app}\Samples"; Flags: onlyifdoesntexist uninsneveruninstall recursesubdirs createallsubdirs
Source: "{#SourceDir}\FluentDiff.*"; DestDir: "{app}"; Flags: ignoreversion; Check: not UseBundled
Source: "{#BundledDir}\FluentDiff.*"; DestDir: "{app}"; Flags: ignoreversion; Check: UseBundled

[Icons]
Name: "{userprograms}\FluentDiff"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\FluentDiff"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "启动 FluentDiff"; Flags: nowait postinstall skipifsilent

[Code]
var
  Bundled: Boolean;
#include "Runtimes.iss"

function UseBundled: Boolean;
begin
  Result := Bundled;
end;

function InitializeSetup: Boolean;
begin
  Result := GetEnv('FLUENTDIFF_WIZARD') <> 'probe';
  if not Result then ProbeRuntimes;
end;

function CheckDestination: string;
var
  OldVersion, NewVersion: Int64;
  Exe: string;
begin
  Result := '';
  if CheckForMutexes('Local\FluentDiff.06B7D21A.Running') then begin
    Result := '请先保存编辑内容并关闭所有 FluentDiff 窗口，再重试。';
    Exit;
  end;
  Exe := ExpandConstant('{app}\{#AppExe}');
  if GetPackedVersion(Exe, OldVersion) and StrToVersion('{#AppVersion}', NewVersion) and
    (ComparePackedVersion(OldVersion, NewVersion) > 0) then
    Result := '此目录已安装更高版本的 FluentDiff，请使用最新的安装包。';
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  Missing: Integer;
begin
  Result := CheckDestination;
  if Result = '' then begin
    try
      Result := CheckRuntimes(AddBackslash(ExpandConstant('{app}')), Bundled, Missing);
      if Result = '' then Result := EnsureRuntimes(Missing, NeedsRestart);
    except
      Result := '无法准备运行组件。' + GetExceptionMessage;
    end;
    { A user can reopen the app during a long download. }
    if Result = '' then Result := CheckDestination;
  end;
  if Result <> '' then begin
    Log(Result);
    ReportFailure(Result);
  end;
end;

{ Explorer integration is opt-in inside the app. A portable copy may now own
  the menu. Never delete a foreign command, value or subtree on uninstall. }
procedure NotifyExplorer(EventId: Integer; Flags: Cardinal; Item1, Item2: THandle);
  external 'SHChangeNotify@shell32.dll stdcall uninstallonly';

procedure DeleteEmptyMenuKey(const Key: string);
var
  Values: TArrayOfString;
begin
  if RegGetValueNames(HKCU, Key, Values) and (GetArrayLength(Values) = 0) then
    RegDeleteKeyIfEmpty(HKCU, Key);
end;

procedure RemoveExplorerVerb(const Kind, Verb, Arg: string; var Changed: Boolean);
var
  Key, Exe, Owner, Command: string;
begin
  Key := 'Software\Classes\' + Kind + '\shell\FluentDiff.' + Verb;
  Exe := ExpandConstant('{app}\{#AppExe}');
  if not RegQueryStringValue(HKCU, Key, 'FluentDiffOwner', Owner) or
     (CompareText(Owner, Exe) <> 0) then Exit;
  if RegKeyExists(HKCU, Key + '\command') then begin
    if not RegQueryStringValue(HKCU, Key + '\command', '', Command) or
       (CompareText(Command, '"' + Exe + '" ' + Arg + ' "%1"') <> 0) then Exit;
    RegDeleteValue(HKCU, Key + '\command', '');
    DeleteEmptyMenuKey(Key + '\command');
  end;
  if (Kind = '*') and (Verb = 'SelectLeft') then RegDeleteValue(HKCU, Key, 'LeftSelection');
  RegDeleteValue(HKCU, Key, '');
  RegDeleteValue(HKCU, Key, 'Icon');
  RegDeleteValue(HKCU, Key, 'MultiSelectModel');
  RegDeleteValue(HKCU, Key, 'FluentDiffOwner');
  DeleteEmptyMenuKey(Key);
  Changed := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Changed: Boolean;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  Changed := False;
  RemoveExplorerVerb('*', 'SelectLeft', '--explorer-left', Changed);
  RemoveExplorerVerb('*', 'Compare', '--explorer-compare', Changed);
  RemoveExplorerVerb('Directory', 'SelectLeft', '--explorer-left', Changed);
  RemoveExplorerVerb('Directory', 'Compare', '--explorer-compare', Changed);
  if Changed then NotifyExplorer($08000000, $2000, 0, 0);
end;
