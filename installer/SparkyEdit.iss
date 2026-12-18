#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\dist\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef RedistDir
  #define RedistDir "redist"
#endif
#ifndef RepoRoot
  #define RepoRoot ".."
#endif

[Setup]
AppId={{7B4E2C91-8A3F-4D6E-9F12-3C8E5A7B1D40}
AppName=SparkyEdit
AppVersion={#AppVersion}
AppVerName=SparkyEdit {#AppVersion}
AppPublisher=SparkyEdit
DefaultDirName={autopf}\SparkyEdit
DefaultGroupName=SparkyEdit
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=SparkyEdit-{#AppVersion}-Setup-x64
SetupIconFile={#RepoRoot}\Assets\SparkyEdit.ico
UninstallDisplayIcon={app}\SparkyEdit.exe
UninstallDisplayName=SparkyEdit
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "associate"; Description: "Associate .sparky project files with SparkyEdit"; GroupDescription: "File associations:"
Name: "crashreports"; Description: "Send anonymous crash and debug reports to help improve SparkyEdit"; GroupDescription: "Diagnostics:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#RedistDir}\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsVCRedist

[Icons]
Name: "{autoprograms}\SparkyEdit"; Filename: "{app}\SparkyEdit.exe"
Name: "{autodesktop}\SparkyEdit"; Filename: "{app}\SparkyEdit.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.sparky"; ValueType: string; ValueName: ""; ValueData: "SparkyEdit.Project"; Flags: uninsdeletevalue; Tasks: associate
Root: HKA; Subkey: "Software\Classes\SparkyEdit.Project"; ValueType: string; ValueName: ""; ValueData: "SparkyEdit Project"; Flags: uninsdeletekey; Tasks: associate
Root: HKA; Subkey: "Software\Classes\SparkyEdit.Project\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\SparkyEdit.exe"",0"; Tasks: associate
Root: HKA; Subkey: "Software\Classes\SparkyEdit.Project\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\SparkyEdit.exe"" ""%1"""; Tasks: associate
Root: HKA; Subkey: "Software\SparkyEdit"; ValueType: dword; ValueName: "SendCrashReports"; ValueData: "1"; Flags: uninsdeletevalue; Tasks: crashreports
Root: HKA; Subkey: "Software\SparkyEdit"; ValueType: dword; ValueName: "SendCrashReports"; ValueData: "0"; Flags: uninsdeletevalue; Tasks: not crashreports

[Run]
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft Visual C++ Redistributable..."; Flags: waituntilterminated; Check: NeedsVCRedist and IsAdminInstallMode
Filename: "{app}\SparkyEdit.exe"; Description: "{cm:LaunchProgram,SparkyEdit}"; Flags: nowait postinstall skipifsilent

[Code]
function NeedsVCRedist(): Boolean;
var
  Installed, Bld: Cardinal;
begin
  Result := True;
  if RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed) and (Installed = 1) then
  begin
    if RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Bld', Bld) and (Bld >= 32532) then
      Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    AppDataDir := ExpandConstant('{localappdata}\SparkyEdit');
    if (not UninstallSilent) and DirExists(AppDataDir) then
    begin
      if MsgBox('Do you also want to delete SparkyEdit caches, logs, settings, and downloaded AI models in:' + #13#10 + AppDataDir + #13#10#13#10 + '(Your projects in Documents will not be deleted.)', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(AppDataDir, True, True, True);
      end;
    end;
  end;
end;
