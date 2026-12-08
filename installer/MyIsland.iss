; BrimPod Inno Setup Installer Script
; ─────────────────────────────────────────────────────────────────
; Usage (Inno Setup 6/7):
;   ISCC.exe installer\MyIsland.iss
; Output: installer\dist\BrimPod-Setup-<version>.exe
;
; ⚠️ Safety Redline:
;   Never bundle inpout*.dll, *.pdb, LhmProbe*, or unsigned *.sys drivers.
; ─────────────────────────────────────────────────────────────────

#define MyAppName "BrimPod"
#define MyAppVersion "1.4.6"
#define MyAppPublisher "BrimPod"
#define MyAppExeName "Island.App.exe"

[Setup]
AppId={{7B1E6C4A-52D8-4E7F-9A63-C5E09FB4D210}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog commandline
OutputDir=dist
OutputBaseFilename=BrimPod-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\MyIsland.Instance
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
Uninstallable=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[CustomMessages]
en.AdminAutoStart=Launch as Administrator at Windows login (skip UAC, enable CPU temp sensors)
ja.AdminAutoStart=Windows ログイン時に管理者権限で自動起動（UAC なし・CPU 温度センサー有効化）
en.DesktopShortcut=Create a &desktop shortcut
ja.DesktopShortcut=デスクトップにショートカットを作成(&D)
en.LaunchNow=Launch {#MyAppName} now (Administrator)
ja.LaunchNow=今すぐ {#MyAppName} を起動（管理者モード）
en.LaunchNowUser=Launch {#MyAppName} now
ja.LaunchNowUser=今すぐ {#MyAppName} を起動

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "inpout*.dll,*.pdb,LhmProbe*.exe,LhmProbe*.dll"
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "adminautostart"; Description: "{cm:AdminAutoStart}"; Check: IsAdminInstallMode
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"

[Run]
Filename: "icacls.exe"; Parameters: """{app}"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""*S-1-5-32-545:(OI)(CI)RX"""; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-admin-autostart"; Flags: runhidden runascurrentuser waituntilterminated; Tasks: adminautostart
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchNow}"; Flags: nowait postinstall skipifsilent runascurrentuser; Check: IsAdminInstallMode
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchNowUser}"; Flags: nowait postinstall skipifsilent; Check: not IsAdminInstallMode

[UninstallRun]
Filename: "reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v BrimPod /f"; Flags: runhidden; RunOnceId: "RemoveBrimPodRun"
Filename: "reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v MyIsland /f"; Flags: runhidden; RunOnceId: "RemoveLegacyMyIslandRun"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""BrimPod-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveBrimPodTask"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""MyIsland-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveLegacyMyIslandTask"

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
procedure InitializeWizard();
var
  CurLower, LocalPrefix, OldPfDir: String;
begin
  { Migrate legacy MyIsland install paths (both %LOCALAPPDATA%\Programs\MyIsland and C:\Program Files\MyIsland) to C:\Program Files\BrimPod }
  if IsAdminInstallMode then
  begin
    CurLower := LowerCase(RemoveBackslashUnlessRoot(WizardForm.DirEdit.Text));
    LocalPrefix := LowerCase(ExpandConstant('{localappdata}'));
    OldPfDir := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{autopf}\MyIsland')));
    if ((LocalPrefix <> '') and (Pos(LocalPrefix, CurLower) = 1)) or (CurLower = OldPfDir) then
      WizardForm.DirEdit.Text := ExpandConstant('{autopf}\{#MyAppName}');
  end;
end;

procedure CleanupLegacyDir(const OldDir: String);
var
  OldUnins: String;
  ResultCode: Integer;
begin
  if CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), RemoveBackslashUnlessRoot(OldDir)) <> 0 then
  begin
    OldUnins := OldDir + '\unins000.exe';
    if FileExists(OldUnins) then
      Exec(OldUnins, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', OldDir, SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssInstall) and IsAdminInstallMode then
  begin
    CleanupLegacyDir(ExpandConstant('{localappdata}\Programs\MyIsland'));
    CleanupLegacyDir(ExpandConstant('{autopf}\MyIsland'));
    DeleteFile(ExpandConstant('{userdesktop}\MyIsland.lnk'));
    DeleteFile(ExpandConstant('{commondesktop}\MyIsland.lnk'));
  end;
end;
