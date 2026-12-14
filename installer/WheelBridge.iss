#define MyAppName "458 Spider Bridge"
#define MyAppVersion "1.4.0"
#define MyAppPublisher "458 Spider Bridge"
#define MyAppExeName "WheelBridge.exe"
#define PublishDir "..\bin\Release\net8.0-windows\win-x64\publish"
#define ViGEmBusSetup "ViGEmBus_1.22.0_x64_x86_arm64.exe"

[Setup]
AppId={{B0E6C6C1-8B7D-4B7C-9B7A-458SPIDERBRIDGE}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=output
OutputBaseFilename=WheelBridge-Setup
Compression=lzma2/ultra64
LZMAUseSeparateProcess=yes
SolidCompression=yes
WizardStyle=modern
InfoBeforeFile=prerequisites.txt
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\pico\main.py"; DestDir: "{app}\pico"; Flags: ignoreversion

[InstallDelete]
; Shipped by 1.3.0 and earlier, no longer needed: the Windows 10 API projection
; and the framework's translated resources. Setup doesn't remove files on its own.
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"
Type: files; Name: "{app}\WinRT.Runtime.dll"
Type: filesandordirs; Name: "{app}\cs"
Type: filesandordirs; Name: "{app}\de"
Type: filesandordirs; Name: "{app}\es"
Type: filesandordirs; Name: "{app}\fr"
Type: filesandordirs; Name: "{app}\it"
Type: filesandordirs; Name: "{app}\ja"
Type: filesandordirs; Name: "{app}\ko"
Type: filesandordirs; Name: "{app}\pl"
Type: filesandordirs; Name: "{app}\pt-BR"
Type: filesandordirs; Name: "{app}\ru"
Type: filesandordirs; Name: "{app}\tr"
Type: filesandordirs; Name: "{app}\zh-Hans"
Type: filesandordirs; Name: "{app}\zh-Hant"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
; The app's "Update now" runs setup silently with /UPDATE=yes after closing itself; start the new version.
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: IsAppUpdate

[UninstallRun]
; Removes the wheel's WinUSB driver package and libwdi's signing certificate, so
; Windows gives the wheel back its Xbox driver. Asks for admin (UAC); declining
; leaves the driver in place. See WheelDriver.RemoveDriverPackages.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--remove-driver"; Verb: "runas"; Flags: shellexec waituntilterminated; RunOnceId: "RemoveWheelDriver"

[Code]
function IsAppUpdate: Boolean;
begin
  Result := CompareText(ExpandConstant('{param:UPDATE|no}'), 'yes') = 0;
end;

function IsViGEmBusInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\ViGEmBus');
end;

{ The app itself installs per user, so only the ViGEmBus driver needs admin:
  run its installer elevated (one UAC prompt), silently, and only if needed. }
procedure InstallViGEmBus;
var
  ResultCode: Integer;
begin
  if IsViGEmBusInstalled then
    Exit;
  WizardForm.StatusLabel.Caption := 'Installing ViGEmBus (virtual controller driver)...';
  { Installed with the app (publish\redist), so its "Install ViGEmBus" button can use it too. }
  if not ShellExec('runas', ExpandConstant('{app}\redist\{#ViGEmBusSetup}'), '/exenoui /qn /norestart', '',
                   SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    MsgBox('ViGEmBus was not installed (the admin prompt was declined or it could not start). ' +
           '458 Spider Bridge needs it to create the virtual controller. Use "Install ViGEmBus" in the app, or install it from ' +
           'https://github.com/nefarius/ViGEmBus/releases', mbError, MB_OK)
  { 3010: installed, reboot needed to finish }
  else if (ResultCode <> 0) and (ResultCode <> 3010) then
    MsgBox('ViGEmBus setup failed (error ' + IntToStr(ResultCode) + '). Try "Install ViGEmBus" in the app, or install it from ' +
           'https://github.com/nefarius/ViGEmBus/releases', mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallViGEmBus;
end;
