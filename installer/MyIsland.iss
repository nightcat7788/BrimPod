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
#define MyAppVersion "1.6.1"
#define MyAppPublisher "BrimPod"
#define MyAppExeName "BrimPod.exe"

[Setup]
AppId={{7B1E6C4A-52D8-4E7F-9A63-C5E09FB4D210}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog commandline
UsePreviousPrivileges=no
DisableDirPage=no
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
LanguageDetectionMethod=locale

[Languages]
Name: "zh_CN"; MessagesFile: "compiler:Default.isl,Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "zh_TW"; MessagesFile: "compiler:Default.isl,Languages\ChineseTraditional.isl"

[CustomMessages]
zh_CN.AdminAutoStart=开机以管理员权限自动启动（免 UAC 弹窗，启用 CPU 温度传感器）
en.AdminAutoStart=Launch as Administrator at Windows login (skip UAC, enable CPU temp sensors)
ja.AdminAutoStart=Windows ログイン時に管理者権限で自動起動（UAC なし・CPU 温度センサー有効化）
zh_TW.AdminAutoStart=開機以系統管理員權限自動啟動（免 UAC 彈窗，啟用 CPU 溫度感測器）
zh_CN.DesktopShortcut=创建桌面快捷方式(&D)
en.DesktopShortcut=Create a &desktop shortcut
ja.DesktopShortcut=デスクトップにショートカットを作成(&D)
zh_TW.DesktopShortcut=建立桌面捷徑(&D)
zh_CN.LaunchNow=立即启动 {#MyAppName}（管理员模式）
en.LaunchNow=Launch {#MyAppName} now (Administrator)
ja.LaunchNow=今すぐ {#MyAppName} を起動（管理者モード）
zh_TW.LaunchNow=立即啟動 {#MyAppName}（系統管理員模式）
zh_CN.LaunchNowUser=立即启动 {#MyAppName}
en.LaunchNowUser=Launch {#MyAppName} now
ja.LaunchNowUser=今すぐ {#MyAppName} を起動
zh_TW.LaunchNowUser=立即啟動 {#MyAppName}

[InstallDelete]
Type: files; Name: "{app}\Island.App.exe"
Type: files; Name: "{app}\createdump.exe"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.json"
Type: files; Name: "{app}\island-logo*"
Type: filesandordirs; Name: "{app}\zh-Hans"

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "inpout*.dll,*.pdb,LhmProbe*.exe,LhmProbe*.dll,*.sys"
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "adminautostart"; Description: "{cm:AdminAutoStart}"; Check: IsAdminInstallMode
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"

[Run]
Filename: "{sys}\icacls.exe"; Parameters: """{app}"" /setowner ""*S-1-5-32-544"" /C /Q"; Flags: runhidden waituntilterminated; Check: ShouldHardenAppDir
Filename: "{sys}\icacls.exe"; Parameters: """{app}"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""*S-1-5-32-545:(OI)(CI)RX"" /Q"; Flags: runhidden waituntilterminated; Check: ShouldHardenAppDir
Filename: "{sys}\icacls.exe"; Parameters: """{app}\*"" /setowner ""*S-1-5-32-544"" /T /C /Q"; Flags: runhidden waituntilterminated; Check: ShouldHardenAppDir
Filename: "{sys}\icacls.exe"; Parameters: """{app}\*"" /reset /T /C /Q"; Flags: runhidden waituntilterminated; Check: ShouldHardenAppDir
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-admin-autostart"; Flags: runhidden runascurrentuser waituntilterminated; Tasks: adminautostart
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchNow}"; Flags: nowait postinstall skipifsilent runascurrentuser; Check: IsAdminInstallMode and WizardIsTaskSelected('adminautostart')
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchNowUser}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: (not IsAdminInstallMode) or (not WizardIsTaskSelected('adminautostart'))

[UninstallRun]
Filename: "{sys}\reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v BrimPod /f"; Flags: runhidden; RunOnceId: "RemoveBrimPodRun"
Filename: "{sys}\reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v MyIsland /f"; Flags: runhidden; RunOnceId: "RemoveLegacyMyIslandRun"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""BrimPod-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveBrimPodTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""MyIsland-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveLegacyMyIslandTask"

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
procedure InitializeWizard();
var
  CurLower, LocalPrefix, CommonPfPrefix, OldUserDir, OldPfDir: String;
begin
  CurLower := LowerCase(RemoveBackslashUnlessRoot(WizardForm.DirEdit.Text));
  LocalPrefix := LowerCase(ExpandConstant('{localappdata}'));
  CommonPfPrefix := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf}')));
  OldUserDir := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}\Programs\MyIsland')));
  OldPfDir := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf}\MyIsland')));

  if IsAdminInstallMode then
  begin
    { Admin mode: migrate legacy %LOCALAPPDATA% or Program Files\MyIsland paths to C:\Program Files\BrimPod }
    if ((LocalPrefix <> '') and (Pos(LocalPrefix, CurLower) = 1)) or (CurLower = OldPfDir) then
      WizardForm.DirEdit.Text := ExpandConstant('{autopf}\{#MyAppName}');
  end
  else
  begin
    { Current-user mode: migrate legacy admin-ACL-locked MyIsland path or Program Files path to %LOCALAPPDATA%\Programs\BrimPod }
    if (CurLower = OldUserDir) or (CurLower = OldPfDir) or ((CommonPfPrefix <> '') and (Pos(CommonPfPrefix, CurLower) = 1)) then
      WizardForm.DirEdit.Text := ExpandConstant('{autopf}\{#MyAppName}');
  end;
end;

function IsSafeRealDirectory(const DirPath: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(RemoveBackslashUnlessRoot(DirPath), FindRec) then
  begin
    try
      Result := ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
                ((FindRec.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) = 0);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function ShouldHardenAppDir(): Boolean;
var
  AppDir, Leaf, Pf, Pf32: String;
begin
  Result := False;
  if not IsAdminInstallMode then Exit;
  AppDir := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
  Pf := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf}')));
  Pf32 := LowerCase(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf32}')));
  Leaf := LowerCase(ExtractFileName(AppDir));
  { Only harden dedicated BrimPod/MyIsland folders or subfolders of Program Files }
  if (Leaf = 'brimpod') or (Leaf = 'myisland') then
  begin
    Result := True;
    Exit;
  end;
  if ((Pf <> '') and (Pos(Pf + '\', AppDir) = 1)) or ((Pf32 <> '') and (Pos(Pf32 + '\', AppDir) = 1)) then
    Result := True;
end;

procedure CleanupLegacyDir(const OldDir: String; const AllowExecUninstaller: Boolean);
var
  OldUnins: String;
  ResultCode: Integer;
begin
  if CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), RemoveBackslashUnlessRoot(OldDir)) <> 0 then
  begin
    if not IsSafeRealDirectory(OldDir) then Exit;
    if AllowExecUninstaller then
    begin
      OldUnins := OldDir + '\unins000.exe';
      if FileExists(OldUnins) then
        Exec(OldUnins, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', OldDir, SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end
    else
    begin
      { Never run binaries or elevated DelTree on user-writable %LOCALAPPDATA%: drop back to the original user token }
      if Pos('"', OldDir) = 0 then
        ExecAsOriginalUser(ExpandConstant('{sys}\cmd.exe'), '/d /c rmdir /s /q "' + OldDir + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B1E6C4A-52D8-4E7F-9A63-C5E09FB4D210}_is1');
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if (CurStep = ssInstall) and IsAdminInstallMode then
  begin
    CleanupLegacyDir(ExpandConstant('{localappdata}\Programs\MyIsland'), False);
    CleanupLegacyDir(ExpandConstant('{autopf}\MyIsland'), True);
    DeleteFile(ExpandConstant('{userdesktop}\MyIsland.lnk'));
    DeleteFile(ExpandConstant('{commondesktop}\MyIsland.lnk'));
  end
  else if (CurStep = ssPostInstall) and (not WizardSilent) then
  begin
    { Write language preference into the original interactive user's %LOCALAPPDATA% even on Over-the-Shoulder UAC }
    if not ExecAsOriginalUser(ExpandConstant('{app}\{#MyAppExeName}'), '--init-language ' + ActiveLanguage, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--init-language ' + ActiveLanguage, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
