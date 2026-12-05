; MyIsland Inno Setup 安装包脚本
; ─────────────────────────────────────────────────────────────────
; 用法（Inno Setup 6/7）：
;   ISCC.exe installer\MyIsland.iss
; 产物：installer\dist\MyIsland-Setup-<版本>.exe
;   默认以管理员权限安装至 C:\Program Files\MyIsland，并默认勾选「免 UAC 弹窗管理员开机自启」；
;   受限环境亦支持通过对话框或 /CURRENTUSER 退回当前用户目录安装。
;
; ⚠️ 安全红线（2026-11-23 事故教训，别删）：
;   1. [Files] 的 Excludes 必须排除 inpout*.dll —— 它一被加载就会自动安装
;      未签名的 inpoutx64.sys 内核驱动并映射 PCIe 物理内存，当天三次蓝屏 0x1EA。
;      源码树 tools\inpout\ 里的 dll 只供本机调试，绝不允许进任何分发物。
;   2. 同理排除 *.pdb（调试符号，用户机器不需要）与 LhmProbe*（探针工具）。
; ─────────────────────────────────────────────────────────────────

#define MyAppName "MyIsland"
#define MyAppVersion "1.3.7"
#define MyAppPublisher "MyIsland"
#define MyAppExeName "Island.App.exe"

[Setup]
AppId={{7B1E6C4A-52D8-4E7F-9A63-C5E09FB4D210}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
; 管理员模式装入 C:\Program Files\MyIsland（天然具备系统级 ACL 保护，支持免弹窗管理员计划任务自启）；
; 用户模式回退 %LOCALAPPDATA%\Programs\MyIsland，均与用户配置目录 %LOCALAPPDATA%\MyIsland 分离
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog commandline
OutputDir=dist
OutputBaseFilename=MyIsland-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
; 运行中的实例自动关闭（与 App.xaml.cs MutexName 一致，升级时关掉旧实例）
AppMutex=Local\MyIsland.Instance
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
; 卸载时把设置/日志留在 %LOCALAPPDATA%\MyIsland（用户数据不随卸载销毁）
Uninstallable=yes

[Files]
; 发布目录整体拷入；排除危险与调试文件（见文件头安全红线）
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "inpout*.dll,*.pdb,LhmProbe*.exe,LhmProbe*.dll"
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "adminautostart"; Description: "开机以管理员权限自动启动（免 UAC 弹窗，直接读取硬件温度）"; GroupDescription: "开机启动："; Check: IsAdminInstallMode
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "附加任务："

[Run]
; 确保自定义安装路径（如 D:\Software\MyIsland）同样具备严格的仅管理员可写 ACL，满足免弹窗计划任务安全校验
Filename: "icacls.exe"; Parameters: """{app}"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"" ""*S-1-5-32-545:(OI)(CI)RX"""; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode
; 勾选管理员开机自启时静默注册免弹窗高权限计划任务
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-admin-autostart"; Flags: runhidden runascurrentuser waituntilterminated; Tasks: adminautostart
; 安装完成后立即以管理员身份启动（避免首次启动还要手动切换权限）
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}（管理员模式）"; Flags: nowait postinstall skipifsilent runascurrentuser; Check: IsAdminInstallMode
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent; Check: not IsAdminInstallMode

[UninstallRun]
; 卸载时清掉应用写入的开机自启项与计划任务，避免留下指向已删路径的失效自启项
Filename: "reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v MyIsland /f"; Flags: runhidden; RunOnceId: "RemoveMyIslandRun"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""MyIsland-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveMyIslandTask"

[UninstallDelete]
; 只清程序安装目录本身残留的空目录结构，不递归误删用户文件且不碰 %LOCALAPPDATA%\MyIsland 用户配置
Type: dirifempty; Name: "{app}"

[Code]
procedure InitializeWizard();
var
  LocalPrefix: String;
begin
  { 从旧版（v1.3.6 及之前装在 %LOCALAPPDATA%\Programs\MyIsland）升级到管理员安装包时，自动切换到 Program Files }
  if IsAdminInstallMode then
  begin
    LocalPrefix := LowerCase(ExpandConstant('{localappdata}'));
    if (LocalPrefix <> '') and (Pos(LocalPrefix, LowerCase(WizardForm.DirEdit.Text)) = 1) then
      WizardForm.DirEdit.Text := ExpandConstant('{autopf}\{#MyAppName}');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  OldDir, OldUnins: String;
  ResultCode: Integer;
begin
  { 正式拷入新文件前，若检测到旧版用户级安装副本，静默卸载清理旧目录与重复卸载项（保留 %LOCALAPPDATA%\MyIsland 用户配置） }
  if (CurStep = ssInstall) and IsAdminInstallMode then
  begin
    OldDir := ExpandConstant('{localappdata}\Programs\{#MyAppName}');
    if CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), RemoveBackslashUnlessRoot(OldDir)) <> 0 then
    begin
      OldUnins := OldDir + '\unins000.exe';
      if FileExists(OldUnins) then
        Exec(OldUnins, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', OldDir, SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
end;
