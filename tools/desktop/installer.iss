; Decision 0019 (PiSharp Desktop): Inno Setup 6 installer script for PiSharp Desktop.
; Builds PiSharp.Desktop-<rid>-<version>-setup.exe from a published self-contained folder
; produced by tools/desktop/publish-desktop.ps1 (invoked through tools/desktop/build-installer.ps1).
;
; Installs per-user by default (%LOCALAPPDATA%\Programs\PiSharp Desktop, no UAC prompt) and
; offers an optional all-users choice (Program Files\PiSharp Desktop) when run interactively.
; Stops running PiSharp.Desktop.exe and PiSharp.Desktop.Host.exe before upgrading or uninstalling,
; removes the HKCU Run autostart entry when it points to this installation, and preserves user
; data in %LOCALAPPDATA%\PiSharpDesktop.

#ifndef MyAppVersion
  #error "MyAppVersion must be defined via /DMyAppVersion=..."
#endif
#ifndef MyNumericVersion
  #error "MyNumericVersion must be defined via /DMyNumericVersion=..."
#endif
#ifndef MyAppRid
  #define MyAppRid "win-x64"
#endif
#ifndef SourceDir
  #error "SourceDir must be defined via /DSourceDir=..."
#endif
#ifndef OutputDir
  #error "OutputDir must be defined via /DOutputDir=..."
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "PiSharp.Desktop-" + MyAppRid + "-" + MyAppVersion + "-setup"
#endif
#ifndef AppIdGuid
  #define AppIdGuid "9F3E6B7E-4D7A-4A5B-9E8C-1D2C5F6A7B80"
#endif
#define AppIdValue "{{" + AppIdGuid + "}"

#if MyAppRid == "win-arm64"
  #define ArchFilter "arm64"
#elif VER >= 0x06030000
  #define ArchFilter "x64compatible"
#else
  #define ArchFilter "x64"
#endif

[Setup]
AppId={#AppIdValue}
AppName=PiSharp Desktop
AppVersion={#MyAppVersion}
AppVerName=PiSharp Desktop {#MyAppVersion}
AppPublisher=PiSharp
AppPublisherURL=https://pisharp.ai
AppSupportURL=https://github.com/jkelly/PiSharp/issues
AppUpdatesURL=https://github.com/jkelly/PiSharp/releases
DefaultDirName={autopf}\PiSharp Desktop
DefaultGroupName=PiSharp Desktop
DisableProgramGroupPage=yes
AllowNoIcons=yes
UsePreviousAppDir=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed={#ArchFilter}
ArchitecturesInstallIn64BitMode={#ArchFilter}
CloseApplications=yes
RestartApplications=no
LicenseFile=..\..\LICENSE
SetupIconFile=..\..\src\PiSharp.Desktop\Assets\PiSharp.ico
UninstallDisplayIcon={app}\PiSharp.Desktop.exe
UninstallDisplayName=PiSharp Desktop
VersionInfoVersion={#MyNumericVersion}
VersionInfoProductName=PiSharp Desktop
VersionInfoProductVersion={#MyNumericVersion}
VersionInfoDescription=PiSharp Desktop Setup
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\PiSharp Desktop"; Filename: "{app}\PiSharp.Desktop.exe"; Comment: "PiSharp Desktop agent workbench"
Name: "{autodesktop}\PiSharp Desktop"; Filename: "{app}\PiSharp.Desktop.exe"; Comment: "PiSharp Desktop agent workbench"; Tasks: desktopicon

[Run]
Filename: "{app}\PiSharp.Desktop.exe"; Description: "{cm:LaunchProgram,PiSharp Desktop}"; Flags: nowait postinstall skipifsilent

[Code]
procedure StopRunningPiSharpProcesses;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM PiSharp.Desktop.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM PiSharp.Desktop.Host.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningPiSharpProcesses;
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningPiSharpProcesses;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunValue: String;
  AppDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'PiSharp Desktop Host', RunValue) then
    begin
      AppDir := Lowercase(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
      if Pos(AppDir, Lowercase(RunValue)) > 0 then
      begin
        RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'PiSharp Desktop Host');
      end;
    end;
  end;
end;
