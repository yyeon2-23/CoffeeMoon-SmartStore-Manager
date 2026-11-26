; Inno Setup script for CoffeeMoon Store Sync.
;
; Installs per user, so no administrator account is ever required. That is a deliberate choice:
; the application only writes to the current user's LocalAppData, and its startup entry lives in
; HKCU, so a machine-wide install would grant privileges it does not need.
;
; Build with:
;   iscc /DAppVersion=0.1.0 /DSourceDir=..\artifacts\publish installer\CoffeeMoon.StoreSync.iss

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\artifacts\publish"
#endif

#define AppName "CoffeeMoon Store Sync"
#define AppNameKorean "커피문 상세페이지 동기화"
#define AppPublisher "Coffee Moon"
#define AppExeName "CoffeeMoon.StoreSync.exe"
#define RunValueName "CoffeeMoonStoreSync"

[Setup]
; A stable AppId is what lets a later version upgrade this install instead of installing beside it.
AppId={{ABD9327D-CB16-4C20-ADF1-25645F088B7C}
AppName={#AppNameKorean}
AppVersion={#AppVersion}
AppVerName={#AppNameKorean} {#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppPublisher}\StoreSync
DefaultGroupName={#AppNameKorean}
DisableProgramGroupPage=yes
DisableDirPage=no
UninstallDisplayName={#AppNameKorean}
UninstallDisplayIcon={app}\{#AppExeName}
OutputDir=Output
OutputBaseFilename=CoffeeMoonStoreSync-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

; Per-user install: {autopf} resolves to %LOCALAPPDATA%\Programs and no UAC prompt appears.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; The published application is win-x64 only.
; "x64" rather than "x64compatible": the newer identifier requires Inno Setup 6.3+, and this script
; must also compile on the 6.x version preinstalled on GitHub-hosted runners.
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
MinVersion=10.0.17763

; The installer is not code signed. There is no certificate for this project, so Windows
; SmartScreen will warn on first run. See docs/TROUBLESHOOTING_KO.md.
SetupIconFile=..\src\CoffeeMoon.StoreSync.App\Assets\app.ico
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
korean.LaunchAfterInstall=설치 후 바로 실행
korean.CreateDesktopIcon=바탕 화면에 바로 가기 만들기
korean.StartWithWindows=Windows 시작 시 자동 실행 (로그인 후 실행됩니다)
english.LaunchAfterInstall=Run after installation
english.CreateDesktopIcon=Create a desktop shortcut
english.StartWithWindows=Start after the current user signs in to Windows

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "{cm:StartWithWindows}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; The self-contained publish output: application, runtime and native dependencies.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; Korean documentation is installed alongside the application for offline reference.
Source: "..\docs\*.md"; DestDir: "{app}\docs"; Flags: ignoreversion skipifsourcedoesntexist
Source: "..\README_KO.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\{#AppNameKorean}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\설정 안내 문서"; Filename: "{app}\docs\SETUP_KO.md"
Name: "{group}\{cm:UninstallProgram,{#AppNameKorean}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppNameKorean}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Per-user startup entry. The path is quoted because the default install directory contains
; spaces, and uninsdeletevalue guarantees the entry is removed when the application is uninstalled.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "{#RunValueName}"; \
    ValueData: """{app}\{#AppExeName}"" --startup"; \
    Flags: uninsdeletevalue; Tasks: startup

; If the startup task is not selected, remove any entry a previous install left behind.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: none; ValueName: "{#RunValueName}"; \
    Flags: deletevalue uninsdeletevalue; Tasks: not startup

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchAfterInstall}"; \
    Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Only files this installer created are removed. Application data under
; %LOCALAPPDATA%\CoffeeMoon\StoreSync -- settings, logs, backups and the operation journal --
; is deliberately left in place so an uninstall or reinstall never destroys a product backup.
Type: filesandordirs; Name: "{app}\docs"

[Code]
{ Refuse to install onto an unsupported Windows build rather than failing later at run time. }
function InitializeSetup(): Boolean;
begin
  Result := True;

  if not IsWin64 then
  begin
    MsgBox('이 프로그램은 64비트 Windows에서만 설치할 수 있습니다.', mbCriticalError, MB_OK);
    Result := False;
  end;
end;

{ Explain, once, that application data survives uninstallation. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    MsgBox('프로그램을 제거했습니다.' + #13#10#13#10 +
           '설정, 로그, 상품 백업은 아래 폴더에 그대로 남아 있습니다:' + #13#10 +
           ExpandConstant('{localappdata}') + '\CoffeeMoon\StoreSync' + #13#10#13#10 +
           '완전히 삭제하려면 이 폴더를 직접 지워 주세요. ' +
           '저장된 인증 정보는 이 Windows 계정에서만 복호화할 수 있습니다.',
           mbInformation, MB_OK);
  end;
end;
