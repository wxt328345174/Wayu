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
  DesktopUrl = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe';
  DesktopHash = 'CB64D47D25E65B95D9A33ACACABC8742BF432DB2CC687E0642765566FC3A3FD3';
  VcUrl = 'https://download.visualstudio.microsoft.com/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835/VC_redist.x64.exe';
  VcHash = '7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835';
  NetRoot = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
  VcRoot = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
var
  Downloads: TDownloadWizardPage;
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
  Downloads := CreateDownloadPage('安装运行库', '正在从微软下载缺少的组件。', nil);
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
    Result := Result + '点击「安装」后会从微软下载并安装以下组件。安装后可能需要重启电脑。' + Missing
  else
    Result := Result + '所需的运行库均已安装。';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
  Result := Result + NewLine + NewLine + '云服务需要你自己的 API 密钥，默认使用腾讯云 TokenHub（广州）。翻译和语音转写可能产生费用。';
end;

{ The filename is a fixed literal. Do not put a user-supplied directory in the command. }
function TrustedRuntime(const Folder, Name, SHA: String): Boolean;
var
  Code: Integer;
  Args: String;
begin
  Result := False;
  if (Name <> 'desktop.exe') and (Name <> 'vc.exe') then exit;
  if CompareText(GetSHA256OfFile(AddBackslash(Folder) + Name), SHA) <> 0 then begin
    Log('Hash mismatch for ' + Name);
    exit;
  end;
  Args := '-NoLogo -NoProfile -NonInteractive -Command "' +
    '$ErrorActionPreference = ''Stop''; $env:PSModulePath = $PSHOME + ''\Modules''; ' +
    'Import-Module ($PSHOME + ''\Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1''); ' +
    '$s = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath ''.\' + Name + '''; ' +
    'if ($s.Status -eq ''Valid'' -and $s.SignerCertificate.Subject -match ''(^|, )O=Microsoft Corporation(,|$)'') {exit 0}; exit 1"';
  Result := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args, Folder,
                 SW_HIDE, ewWaitUntilTerminated, Code, nil);
  Log('Publisher check: ' + Name + ', exit ' + IntToStr(Code));
  Result := Result and (Code = 0);
end;

#ifndef WayuCheck
function InstallRuntime(const Name, Title, SHA: String): String;
var
  ExitCode: Integer;
  Folder: String;
begin
  Folder := ExpandConstant('{tmp}');
  Result := Title + ' 的签名或文件校验失败，已停止安装。';
  if not TrustedRuntime(Folder, Name, SHA) then exit;
  Downloads.SetText('正在安装 ' + Title, '请稍候。');
  Result := '无法启动 ' + Title + ' 安装程序。';
  if not Exec(AddBackslash(Folder) + Name, '/install /passive /norestart', Folder,
              SW_SHOW, ewWaitUntilTerminated, ExitCode) then exit;
  Result := '';
  if ExitCode = 3010 then RestartPending := True
  else if (ExitCode <> 0) and (ExitCode <> 1638) then
    Result := Title + ' 安装未完成，返回代码 ' + IntToStr(ExitCode) + '。请按安装说明手动安装运行库后重试。'
  else if ((Name = 'desktop.exe') and not HasDesktop) or ((Name = 'vc.exe') and not HasVC) then
    Result := '未检测到 ' + Title + '，请重启电脑后重试。';
end;
#endif

procedure QueueRuntimes(NeedDesktop, NeedVc: Boolean);
begin
  Downloads.Clear;
  if NeedDesktop then Downloads.Add(DesktopUrl, 'desktop.exe', DesktopHash);
  if NeedVc then Downloads.Add(VcUrl, 'vc.exe', VcHash);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedDesktop, NeedVc: Boolean;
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
    Result := 'Runtime condition check failed';
  if not TrustedRuntime('{#Prereqs}', 'desktop.exe', DesktopHash) or
     not TrustedRuntime('{#Prereqs}', 'vc.exe', VcHash) or
     TrustedRuntime('{#Prereqs}', 'desktop.exe', VcHash) then Result := 'Prerequisite trust check failed';
#ifdef CheckDownloads
  QueueRuntimes(True, True);
  Downloads.Show;
  try
    Downloads.Download;
    if not TrustedRuntime(ExpandConstant('{tmp}'), 'desktop.exe', DesktopHash) or
       not TrustedRuntime(ExpandConstant('{tmp}'), 'vc.exe', VcHash) then
      Result := 'Runtime download check failed';
  finally
    Downloads.Hide;
  end;
#endif
#else
  if not (NeedDesktop or NeedVc) then exit;
  QueueRuntimes(NeedDesktop, NeedVc);
  Downloads.Show;
  try
    try
      Downloads.Download;
      if NeedDesktop then Result := InstallRuntime('desktop.exe', '.NET 10 桌面运行时 x64', DesktopHash);
      if NeedVc and (Result = '') then Result := InstallRuntime('vc.exe', 'Visual C++ v14 x64', VcHash);
    except
      Result := '运行库下载或校验未完成。请检查网络，或按安装说明手动安装运行库后重试。' + #13#10 + GetExceptionMessage;
    end;
  finally
    Downloads.Hide;
  end;
#endif
end;

function NeedRestart: Boolean;
begin
  Result := RestartPending;
end;
