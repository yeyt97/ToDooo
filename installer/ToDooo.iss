; ToDooo per-user installer (Inno Setup 6).
; Build: ISCC.exe /DAppVersion=1.5.0 /DSourceDir=<absolute publish dir> installer\ToDooo.iss
; Installs into %LocalAppData%\Programs\ToDooo, so no UAC prompt.
; User data lives in %LocalAppData%\ToDooo and is intentionally preserved on uninstall.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\out\publish"
#endif

[Setup]
AppId={{B7E4A1C2-3F5D-4B8E-9A61-7C2D4E9F1B03}
AppName=ToDooo
AppVersion={#AppVersion}
AppVerName=ToDooo {#AppVersion}
AppPublisher=yyt
AppPublisherURL=https://github.com/yeyt97/ToDooo
AppSupportURL=https://github.com/yeyt97/ToDooo/issues
AppUpdatesURL=https://github.com/yeyt97/ToDooo/releases
DefaultDirName={localappdata}\Programs\ToDooo
DefaultGroupName=ToDooo
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\publish
OutputBaseFilename=ToDooo-{#AppVersion}-setup
SetupIconFile=..\src\ToDooo.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\ToDooo.exe
UninstallDisplayName=ToDooo
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=force
CloseApplicationsFilter=ToDooo.exe
; 装完不重启系统，也不让 Inno 自己把程序拉起来（重启由 [Run] 负责，避免拉起两份）。
RestartApplications=no
VersionInfoVersion={#AppVersion}

[Code]
{ 应用内自动更新会传 /AUTOUPDATE，用来区分「静默部署」和「更新后要重新打开」。 }
function IsAutoUpdate: Boolean;
begin
  Result := ExpandConstant('{param:AUTOUPDATE|0}') = '1';
end;

{ 覆盖文件前先把在跑的 ToDooo 结束掉。
  只要没有文件被占用，Inno 就不会排「必须重启计算机」——用户装完直接就是新版本。 }
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ToDooo.exe /T', '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(400);
  end;
end;

// 命令行入口：把安装目录下的 cli 子目录追加到用户 PATH，只加一次。
// per-user 安装（PrivilegesRequired=lowest），所以只写 HKCU，不碰系统级 PATH。
function NeedsAddPath(Param: string): Boolean;
var
  OrigPath: string;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', OrigPath) then
  begin
    Result := True;
    exit;
  end;

  // 前后各补一个分号，开头 / 中间 / 结尾三种位置就能用同一个判断。
  Result := Pos(';' + Uppercase(Param) + ';', ';' + Uppercase(OrigPath) + ';') = 0;
end;

procedure RemoveFromUserPath(Param: string);
var
  OrigPath: string;
  Needle: string;
  At: Integer;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', OrigPath) then
    exit;

  Needle := ';' + Param;
  At := Pos(Uppercase(Needle), Uppercase(OrigPath));
  if At = 0 then
    exit;

  Delete(OrigPath, At, Length(Needle));
  RegWriteExpandStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', OrigPath);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveFromUserPath(ExpandConstant('{app}\cli'));
end;

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
; 让 td 能直接在终端里敲：把 {app}\cli 追加到用户 PATH，已经在了就不重复加。
; 卸载时由 CurUninstallStepChanged 把这一个条目摘掉，不会动别的 PATH 内容。
Root: HKCU; Subkey: "Environment"; ValueType: expandsz; ValueName: "Path"; \
    ValueData: "{olddata};{app}\cli"; Check: NeedsAddPath('{app}\cli'); Flags: preservestringtype

[Icons]
Name: "{autoprograms}\ToDooo"; Filename: "{app}\ToDooo.exe"
Name: "{autodesktop}\ToDooo"; Filename: "{app}\ToDooo.exe"; Tasks: desktopicon

[Run]
; 普通安装：向导最后一页勾选启动；静默安装不启动。
Filename: "{app}\ToDooo.exe"; Description: "{cm:LaunchProgram,ToDooo}"; Flags: nowait postinstall skipifsilent
; 应用内自动更新：带 /AUTOUPDATE 时无论 silent 与否都拉起新版本。
Filename: "{app}\ToDooo.exe"; Flags: nowait runhidden; Check: IsAutoUpdate

; No [UninstallDelete] entries: %LocalAppData%\ToDooo (todo.db, settings.json, backups) is kept on uninstall.