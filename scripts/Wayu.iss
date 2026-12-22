; Build with scripts/Build-Setup.ps1. The test build never starts a prerequisite.
[Setup]
AppId=Wayu
AppName=瓦语
AppVersion={#WayuVersion}
AppPublisher=Wayu
AppPublisherURL=https://github.com/wxt328345174/Wayu
AppSupportURL=https://github.com/wxt328345174/Wayu/issues
VersionInfoCompany=Wayu
VersionInfoProductName=瓦语
VersionInfoDescription=瓦语安装程序
VersionInfoVersion={#WayuVersion}.0
VersionInfoProductVersion={#WayuVersion}
SetupIconFile=..\src\Wayu\Assets\Wayu.ico
UninstallDisplayIcon={app}\Wayu.exe
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
WizardStyle=modern
Compression=lzma2/normal
SolidCompression=yes
DisableProgramGroupPage=yes
DisableDirPage=yes
UsePreviousAppDir=no
CloseApplications=no
RestartApplications=no
OutputDir={#Output}
#ifdef WayuCheck
OutputBaseFilename=TestSetup
PrivilegesRequired=lowest
DefaultDirName={#Output}\test-install
AppMutex=Local\WayuCheck{#TestId}
Uninstallable=no
CreateUninstallRegKey=no
#else
OutputBaseFilename=Wayu-{#WayuVersion}-Setup
PrivilegesRequired=admin
DefaultDirName={autopf}\Wayu
AppMutex=Local\WayuSubtitlesDesktop
Uninstallable=not PortableUpdate
CreateUninstallRegKey=not PortableUpdate
#endif

[Languages]
Name: "zhcn"; MessagesFile: "{#Chinese}"

[Messages]
SetupAppRunningError=瓦语正在运行。请右击托盘里的瓦语图标，选「退出瓦语」，再继续安装。
UninstallAppRunningError=请先从托盘退出瓦语，再继续卸载。
FinishedLabel=瓦语已安装。请从开始菜单打开瓦语，在「模型配置」中设置翻译和语音识别。只有队友语音需要另外安装 VB-CABLE。

[InstallDelete]
; Only the retired Windows Graphics Capture dependencies shipped in earlier releases.
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"; Check: not Updating
Type: files; Name: "{app}\WinRT.Runtime.dll"; Check: not Updating
Type: files; Name: "{app}\licenses\CsWinRT.txt"; Check: not Updating
Type: files; Name: "{app}\licenses\WindowsSdk.rtf"; Check: not Updating

[Files]
; These are extracted only when missing, never installed into the app directory.
Source: "{#DesktopFile}"; Flags: dontcopy nocompression
Source: "{#VcFile}"; Flags: dontcopy nocompression
#include FileList

#ifndef WayuCheck
[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"; Flags: unchecked

[Icons]
Name: "{commonprograms}\瓦语"; Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Check: not Updating
Name: "{commondesktop}\瓦语"; Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: not Updating

[Run]
Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Flags: nowait runascurrentuser; Check: Updating
#endif

[Code]
const
  DesktopHash = '{#DesktopHash}';
  VcHash = '{#VcHash}';
  NetRoot = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
  VcRoot = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
var
  RuntimePage: TOutputProgressWizardPage;
  RestartPending: Boolean;
  Backup: String;
  Originals: TStringList;
  Committed: Boolean;

function PortableUpdate: Boolean;
begin
  Result := ExpandConstant('{param:WAYUUPDATE}') = 'portable';
end;

function Updating: Boolean;
begin
  Result := PortableUpdate or (ExpandConstant('{param:WAYUUPDATE}') = 'installed');
end;

function InitializeSetup: Boolean;
var
  I: Integer;
begin
  Result := True;
  if not Updating then exit;
  { Let the parent finish stopping capture and saving settings before AppMutex is checked. }
  for I := 1 to 300 do begin
#ifdef WayuCheck
    if not CheckForMutexes('Local\WayuCheck{#TestId}') then exit;
#else
    if not CheckForMutexes('Local\WayuSubtitlesDesktop') then exit;
#endif
    Sleep(100);
  end;
  MsgBox('瓦语尚未退出，已停止更新。请退出后重试。', mbError, MB_OK);
  Result := False;
end;

function Attributes(Path: String): Integer;
  external 'GetFileAttributesW@kernel32.dll stdcall';

procedure SaveOriginal(Name: String);
var
  Source, Parent, Saved: String;
begin
  Source := ExpandConstant('{app}\') + Name;
  Parent := Source;
  while Length(Parent) > Length(ExpandConstant('{app}')) do begin
    if (Attributes(Parent) <> -1) and ((Attributes(Parent) and $400) <> 0) then
      RaiseException('更新目录中存在链接，请手动更新。');
    Parent := ExtractFileDir(Parent);
  end;
  if not FileExists(Source) then exit;
  Saved := Backup + '\' + Name;
  if not ForceDirectories(ExtractFileDir(Saved)) then RaiseException('无法创建备份子目录。');
  if not RenameFile(Source, Saved) then RaiseException('无法备份程序文件，请关闭占用文件的程序后重试。');
  Originals.Add(Name);
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if not Updating then exit;
  if Step = ssInstall then begin
    if (Attributes(ExpandConstant('{app}')) and $400) <> 0 then
      RaiseException('更新目录为链接，请手动更新。');
#ifndef WayuCheck
    if CheckForMutexes('Local\WayuSubtitlesDesktop') then RaiseException('瓦语正在运行，已停止更新。');
#endif
    Backup := ExpandConstant('{app}\Wayu-backup-') + GetDateTimeString('yyyymmddhhnnss', '-', ':');
    if not CreateDir(Backup) then RaiseException('无法创建备份目录，已停止更新。');
    Originals := TStringList.Create;
    { Only touch the exact payload. A portable directory may contain unrelated user files. }
#include BackupList
#ifdef WayuCheck
    { Force a real write error after Wayu.dll has been replaced. }
    if ExpandConstant('{param:FAILUPDATE}') = '1' then
      CreateDir(ExpandConstant('{app}\Wayu.deps.json'));
#endif
  end;
  if Step = ssPostInstall then Committed := True;
end;

procedure DeinitializeSetup;
var
  I: Integer;
  Saved, Target: String;
  Failed: Boolean;
begin
  if Originals = nil then exit;
#ifdef WayuCheck
  if ExpandConstant('{param:FAILUPDATE}') = '1' then RemoveDir(ExpandConstant('{app}\Wayu.deps.json'));
#endif
  Failed := False;
  for I := 0 to Originals.Count - 1 do begin
    Saved := Backup + '\' + Originals[I];
    Target := ExpandConstant('{app}\') + Originals[I];
    if Committed then DeleteFile(Saved)
    else begin
      if FileExists(Target) then DeleteFile(Target);
      if not RenameFile(Saved, Target) then Failed := True;
    end;
  end;
  if Failed then MsgBox('恢复未完成，原文件保存在 ' + Backup, mbError, MB_OK)
  else begin
    for I := 0 to Originals.Count - 1 do begin
      Target := ExtractFileDir(Backup + '\' + Originals[I]);
      while (Target <> Backup) and RemoveDir(Target) do Target := ExtractFileDir(Target);
    end;
    RemoveDir(Backup);
  end;
  Originals.Free;
end;

function IsRelease10(const Version: String): Boolean;
var
  Patch: Integer;
begin
  Patch := StrToIntDef(Copy(Version, 6, Length(Version)), -1);
  Result := (Patch >= 0) and (Version = '10.0.' + IntToStr(Patch));
end;

function HasDesktop: Boolean;
var
  Base, V: String;
  Versions: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if not RegQueryStringValue(HKLM32, NetRoot, 'InstallLocation', Base) then
    Base := ExpandConstant('{commonpf64}\dotnet');
  if not RegGetValueNames(HKLM32, NetRoot + '\sharedfx\Microsoft.WindowsDesktop.App', Versions) then exit;
  Base := AddBackslash(Base);
  for I := 0 to GetArrayLength(Versions) - 1 do begin
    V := Versions[I];
    if IsRelease10(V) and FileExists(Base + 'shared\Microsoft.WindowsDesktop.App\' + V + '\PresentationFramework.dll')
      and FileExists(Base + 'shared\Microsoft.NETCore.App\' + V + '\coreclr.dll') then begin
      Result := True;
      exit;
    end;
  end;
end;

function VcSupported(Major, Minor, Build: Cardinal): Boolean;
begin
  Result := (Major > 14) or ((Major = 14) and ((Minor > 44) or ((Minor = 44) and (Build >= 35211))));
end;

function HasVC: Boolean;
var
  Installed, Major, Minor, Build: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, VcRoot, 'Installed', Installed) and (Installed = 1)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Major', Major)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Minor', Minor)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Bld', Build)
    and VcSupported(Major, Minor, Build)
    and FileExists(ExpandConstant('{sys}\msvcp140.dll')) and FileExists(ExpandConstant('{sys}\vcruntime140_1.dll'));
end;

procedure InitializeWizard;
begin
  RuntimePage := CreateOutputProgressPage('安装运行库', '正在使用安装包自带的组件。');
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Missing: String;
begin
  Missing := '';
  if not HasDesktop then Missing := Missing + NewLine + Space + '.NET 10 桌面运行时 x64';
  if not HasVC then Missing := Missing + NewLine + Space + 'Visual C++ v14 x64 运行库';
  Result := MemoDirInfo + NewLine + NewLine;
  if Missing <> '' then
    Result := Result + '以下组件已包含在安装包中，无需联网下载。安装后可能需要重启电脑。' + Missing
  else
    Result := Result + '所需的运行库均已安装。';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
  Result := Result + NewLine + NewLine + '安装完成后，云端翻译和语音识别需要网络和你自己的 API 密钥，可能产生费用。';
end;

function RuntimeResult(const Title: String; ExitCode: Integer; Detected: Boolean): String;
begin
  Result := '';
  if ExitCode = 3010 then RestartPending := True
  else if (ExitCode <> 0) and (ExitCode <> 1638) then
    Result := Title + ' 安装未完成，返回代码 ' + IntToStr(ExitCode) + '。请重启后重试，或用 ZIP 中 runtimes 文件夹内的安装程序修复。'
  else if not Detected then
    Result := '未检测到 ' + Title + '，请重启电脑后重试。';
end;

function InstallRuntime(const Name, Title, SHA: String): String;
var
  Folder, Path: String;
#ifndef WayuCheck
  ExitCode: Integer;
  Detected: Boolean;
#endif
begin
  Folder := ExpandConstant('{tmp}');
  Path := AddBackslash(Folder) + Name;
  RuntimePage.SetText('正在提取并校验 ' + Title, '');
  { The build verifies the Microsoft signature. Check the exact signed bytes
    locally, without querying certificate servers or invoking PowerShell. }
  if not FileExists(Path) then ExtractTemporaryFile(Name);
  Result := Title + ' 文件校验失败。请重新获取完整的瓦语安装包。';
  if CompareText(GetSHA256OfFile(Path), SHA) <> 0 then begin
    Log('Runtime hash mismatch: ' + Name);
    exit;
  end;
  Log('Verified embedded runtime: ' + Name);
#ifdef WayuCheck
  { Exercise the production extraction path without changing the machine. }
  Result := RuntimeResult(Title, 0, True);
#else
  RuntimePage.SetText('正在安装 ' + Title, '请稍候。');
  Result := '无法启动 ' + Title + ' 安装程序。';
  if not Exec(Path, '/install /passive /norestart', Folder,
              SW_SHOW, ewWaitUntilTerminated, ExitCode) then exit;
  Log('Runtime exit: ' + Name + ' ' + IntToStr(ExitCode));
  if Name = 'desktop.exe' then Detected := HasDesktop else Detected := HasVC;
  Result := RuntimeResult(Title, ExitCode, Detected);
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedDesktop, NeedVc: Boolean;
#ifdef WayuCheck
  Scenario: String;
#endif
begin
  Result := '';
  if Updating and ((CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{param:DIR}')), ExpandConstant('{app}')) <> 0)
     or not FileExists(ExpandConstant('{app}\Wayu.exe')) or not FileExists(ExpandConstant('{app}\Wayu.dll'))) then begin
    Result := '找不到原程序目录，已停止更新。';
    exit;
  end;
  NeedDesktop := not HasDesktop;
  NeedVc := not HasVC;
  Log('Desktop needed: ' + IntToStr(Ord(NeedDesktop)) + ', VC needed: ' + IntToStr(Ord(NeedVc)));
#ifdef WayuCheck
  if not IsRelease10('10.0.0') or IsRelease10('10.0.1-preview') or IsRelease10('9.0.5') or
     not VcSupported(14,44,35211) or VcSupported(14,43,35000) or VcSupported(14,44,35210) then
    RaiseException('Runtime condition check failed');
  if (RuntimeResult('test', 0, False) = '') or (RuntimeResult('test', 1638, True) <> '') or
     (RuntimeResult('test', 1638, False) = '') or (RuntimeResult('test', 1603, True) = '') or
     (RuntimeResult('test', 3010, False) <> '') or not RestartPending then
    RaiseException('Runtime exit code check failed');
  RestartPending := False;
  Scenario := ExpandConstant('{param:RUNTIMETEST|both}');
  NeedDesktop := (Scenario = 'both') or (Scenario = 'desktop') or (Scenario = 'corrupt');
  NeedVc := (Scenario = 'both') or (Scenario = 'vc') or (Scenario = 'corrupt');
  if Scenario = 'corrupt' then
    if not SaveStringToFile(ExpandConstant('{tmp}\desktop.exe'), 'invalid', False) then
      RaiseException('Cannot prepare corrupt test fixture');
#endif
  if not (NeedDesktop or NeedVc) then exit;
  RuntimePage.Show;
  try
    try
      if NeedDesktop then Result := InstallRuntime('desktop.exe', '.NET 10 桌面运行时 x64', DesktopHash);
      if NeedVc and (Result = '') then Result := InstallRuntime('vc.exe', 'Visual C++ v14 x64', VcHash);
    except
      Log('Runtime extraction or installation failed: ' + GetExceptionMessage);
      Result := '无法读取或安装内置运行库，请检查磁盘空间和安装包完整性后重试。';
    end;
  finally
    RuntimePage.Hide;
  end;
end;

function NeedRestart: Boolean;
begin
  Result := RestartPending;
end;
