#ifndef QBoxVersion
  #error QBoxVersion is required
#endif

[Setup]
AppId={{864B08EE-B961-4784-A286-0842D31E8D15}
AppName=QBox
AppVersion={#QBoxVersion}
VersionInfoVersion={#QBoxVersion}.0
DefaultDirName={localappdata}\Programs\QBox
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\src\QBox.Desktop\Assets\QBox.ico
UninstallDisplayIcon={app}\QBox.exe
OutputDir={#ReleaseDirectory}
OutputBaseFilename=QBox-Setup-{#QBoxVersion}-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#ChineseMessages}"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"

[Files]
Source: "{#ReleaseDirectory}\QBox.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDirectory}\QBox.DesktopGuard.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDirectory}\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion
; SQLite 原生驱动独立于单文件主程序，安装后必须与 QBox.exe 同目录。
Source: "{#ReleaseDirectory}\e_sqlite3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDirectory}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDirectory}\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDirectory}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\QBox\Installer"; ValueType: string; ValueName: "InstallDirectory"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty

[Icons]
Name: "{userprograms}\QBox"; Filename: "{app}\QBox.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\QBox"; Filename: "{app}\QBox.exe"; WorkingDir: "{app}"; Comment: "QBox 安装版快捷方式"; Tasks: desktopicon; Check: MayCreateDesktopIcon; Flags: uninsneveruninstall

[Run]
Filename: "{app}\QBox.exe"; Description: "启动 QBox"; Flags: nowait postinstall skipifsilent
Filename: "{app}\QBox.exe"; Check: IsAutomaticUpdate; Flags: nowait skipifnotsilent

[Code]
const
  RuntimeHelp = 'https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0';
  MenuKey = 'Software\Classes\DesktopBackground\Shell\QBox.DesktopOrganizer';
  DesktopIconDescription = 'QBox 安装版快捷方式';

procedure SHChangeNotify(EventId: LongWord; Flags: LongWord; Item1: LongWord; Item2: LongWord);
  external 'SHChangeNotify@shell32.dll stdcall';
function CreateFileForWrite(const FileName: String; Access, Sharing, Security, Creation, Flags, Template: LongWord): Integer;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHandle(Handle: Integer): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsAutomaticUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:QBOXUPDATE|0}') = '1');
end;

function HasFramework(const Root, Framework, LibraryName: String): Boolean;
var
  Directory: String;
  Candidate: TFindRec;
begin
  Result := False;
  Directory := AddBackslash(Root) + 'shared\' + Framework + '\';
  if FindFirst(Directory + '10.0.*', Candidate) then
  try
    repeat
      if (Candidate.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and
         (StrToIntDef(Copy(Candidate.Name, 6, Length(Candidate.Name)), -1) >= 0) and
         FileExists(Directory + Candidate.Name + '\' + LibraryName) then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(Candidate);
  finally
    FindClose(Candidate);
  end;
end;

function HasDesktopRuntime: Boolean;
var
  Root: String;
begin
  if not RegQueryStringValue(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Root) then
    Root := ExpandConstant('{commonpf64}\dotnet');
  { 只认 x64 安装根目录下的正式 10.0 桌面运行时，普通运行时不足以启动 WPF。 }
  Result := FileExists(AddBackslash(Root) + 'dotnet.exe') and
    HasFramework(Root, 'Microsoft.NETCore.App', 'coreclr.dll') and
    HasFramework(Root, 'Microsoft.WindowsDesktop.App', 'PresentationFramework.dll');
end;

function InitializeSetup: Boolean;
var
  Answer, ErrorCode: Integer;
begin
  Result := False;
  while not HasDesktopRuntime do
  begin
    if WizardSilent then
    begin
      Log('缺少 x64 .NET 10 桌面运行时。');
      Exit;
    end;
    Answer := MsgBox('QBox 需要 x64 .NET 10 桌面运行时。' + #13#10 +
      '选“是”打开微软下载页，选“否”重新检测，选“取消”退出安装。', mbConfirmation, MB_YESNOCANCEL);
    if Answer = IDCANCEL then Exit;
    if Answer = IDYES then
      ShellExec('open', RuntimeHelp, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
  Result := True;
end;

function IsReplaceable(const Path: String): Boolean;
var
  Handle: Integer;
begin
  Result := True;
  if not FileExists(Path) then Exit;
  Handle := CreateFileForWrite(Path, $40000000, 7, 0, 3, 0, 0);
  Result := Handle <> -1;
  if Result then CloseHandle(Handle);
end;

function QBoxIsStopped: Boolean;
var
  Output: TExecOutput;
  Code, SidStart: Integer;
  Line, Sid, Mutex: String;
begin
  Result := False;
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\whoami.exe'), '/user /fo csv /nh',
    ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code, Output) then Exit;
  if (Code <> 0) or Output.Error or (GetArrayLength(Output.StdOut) = 0) then Exit;
  Line := Trim(Output.StdOut[0]);
  SidStart := Pos(',"S-', Line);
  if (SidStart = 0) or (Copy(Line, Length(Line), 1) <> '"') then Exit;
  Sid := Copy(Line, SidStart + 2, Length(Line) - SidStart - 2);
  { 与 QBox 正式配置的单实例标识一致，避免拦截同名程序和独立测试实例。 }
  Mutex := 'Local\QBox.Desktop.' + Uppercase(Copy(GetSHA256OfString(Utf8Encode(
    Sid + Uppercase(ExpandConstant('{localappdata}\QBox')))), 1, 24));
  Result := not CheckForMutexes(Mutex) and
    IsReplaceable(ExpandConstant('{app}\QBox.exe')) and
    IsReplaceable(ExpandConstant('{app}\QBox.DesktopGuard.exe')) and
    IsReplaceable(ExpandConstant('{app}\qbox_engine.dll'));
end;

function WaitForQBox(Silent: Boolean): Boolean;
begin
  repeat
    Result := QBoxIsStopped;
    if Result or Silent then Exit;
  until MsgBox('请先从任务栏托盘退出 QBox，等桌面恢复、后台任务结束后再重试。', mbConfirmation, MB_RETRYCANCEL) <> IDRETRY;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Attempt: Integer;
begin
  Result := '';
  if IsAutomaticUpdate then
  begin
    { 下载方启动安装器后按正常流程退出，等待索引进程和桌面守护退出再开始覆盖。 }
    for Attempt := 1 to 60 do
    begin
      if QBoxIsStopped then Exit;
      Sleep(500);
    end;
    Result := 'QBox 后台进程未及时退出，更新尚未安装。请退出 QBox 后重试。';
    Exit;
  end;
  if not WaitForQBox(WizardSilent) then
    Result := '无法确认 QBox 已退出，安装尚未开始。';
end;

function InitializeUninstall: Boolean;
begin
  Result := WaitForQBox(UninstallSilent);
  if not Result then Log('无法确认 QBox 已退出，卸载尚未开始。');
end;

function OwnsShortcut(const Path, Target, Description: String): Boolean;
var
  Shell, Shortcut: Variant;
begin
  Result := False;
  if not FileExists(Path) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(Path);
    Result := (Shortcut.Description = Description) and (CompareText(Shortcut.TargetPath, Target) = 0);
  except
    Log('无法检查 QBox 快捷方式：' + GetExceptionMessage);
  end;
end;

function DesktopIconPath: String;
begin
  Result := ExpandConstant('{userdesktop}\QBox.lnk');
end;

function MayCreateDesktopIcon: Boolean;
begin
  { 应用内更新保留当前用户对桌面快捷方式的选择。 }
  if IsAutomaticUpdate then
  begin
    Result := False;
    Exit;
  end;
  Result := not FileExists(DesktopIconPath) or
    OwnsShortcut(DesktopIconPath, ExpandConstant('{app}\QBox.exe'), DesktopIconDescription);
end;

procedure RemoveDesktopIcon;
begin
  if OwnsShortcut(DesktopIconPath, ExpandConstant('{app}\QBox.exe'), DesktopIconDescription) then
    DeleteFile(DesktopIconPath);
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if (Step = ssPostInstall) and not IsAutomaticUpdate and not WizardIsTaskSelected('desktopicon') then RemoveDesktopIcon;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Path, Target, Icon: String;
begin
  if Step <> usUninstall then Exit;
  RemoveDesktopIcon;
  Target := ExpandConstant('{app}\QBox.exe');
  { 同名入口可能已改指免安装版，卸载时按所有权和目标路径同时确认。 }
  if RegQueryStringValue(HKCU, MenuKey, 'QBoxOwner', Icon) and (Icon = 'QBox.DesktopOrganizer.v1') and
     RegQueryStringValue(HKCU, MenuKey, 'Icon', Icon) and (CompareText(Icon, '"' + Target + '",0') = 0) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, MenuKey);
    SHChangeNotify($08000000, 0, 0, 0);
  end;
  Path := ExpandConstant('{userstartup}\QBox.Organizer.Startup.lnk');
  if OwnsShortcut(Path, Target, 'QBox 桌面整理启动项') then DeleteFile(Path);
end;
