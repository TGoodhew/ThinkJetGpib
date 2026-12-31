; ThinkJetGpib's installer. Built by packaging\Build-Installer.ps1, which publishes ThinkJetGpib.exe into a
; stage folder and passes the version and paths in as defines. Modelled on GPIB-MCP's (packaging\GpibMcp.iss)
; and ManualForge's.
;
; For all users, as administrator: it installs a printer driver, a printer and a service. Setup copies
; ThinkJetGpib.exe into Program Files (x86)\ThinkJetGpib, where the bridge service runs it from, then runs
; `ThinkJetGpib.exe --configure`, which builds and signs the driver catalog on this PC and installs the
; driver, the RAW port, the printer and the service (src\ThinkJetGpib\Scripts\install.ps1). Uninstalling
; runs `--unconfigure` first, which removes all of that, the signing certificate and the settings.
;
; NI-VISA is a prerequisite this does NOT install: it is large, needs a restart and comes under NI's
; licence. Setup checks for it before installing anything, with the program's own `--check`.
;
; Command line (as well as Inno Setup's own /SILENT, /VERYSILENT, /LOG=...):
;   /ADDRESS=5                the printer's GPIB primary address; the page is skipped when this is given
;   /LISTENONLY=1             the printer's Listen Always switch is on (0: off; left out: as it was, or off)
;   /MERGETASKS="!testpage"   no Windows test page at the end

#ifndef AppVersion
  #error Build with packaging\Build-Installer.ps1, which supplies the version and the staged build.
#endif

#define AppName "ThinkJet GPIB Printer (HP 2225)"
#define Exe "ThinkJetGpib.exe"
#define ServiceName "ThinkJetGpib"

[Setup]
AppId={{13490F82-A56B-4398-9E85-05D39FB89E2C}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Tony Goodhew
AppPublisherURL=https://github.com/TGoodhew/ThinkJetGpib
AppSupportURL=https://github.com/TGoodhew/ThinkJetGpib/issues
AppCopyright=Copyright (c) 2026 Tony Goodhew. MIT License.
VersionInfoVersion={#FileVersion}
VersionInfoProductName={#AppName}
; The pre-Inno installer used this folder too, so the service path and the README stay right. The program
; is 32-bit, to match NI-VISA's 32-bit stack, and so lives in the 32-bit Program Files.
DefaultDirName={commonpf32}\ThinkJetGpib
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
; The driver is x64 only (TJ2225.inf: NTamd64).
ArchitecturesAllowed=x64compatible
MinVersion=10.0
LicenseFile={#RepoDir}\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=ThinkJetGpib-Setup-{#AppVersion}
UninstallDisplayIcon={app}\{#Exe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
UninstallLogging=yes
; The service holds the program open. PrepareToInstall stops it, rather than the Restart Manager.
CloseApplications=no
RestartApplications=no
#ifdef Sign
; Build-Installer.ps1 -SignScript defines Sign and the thinkjetgpib sign tool; the uninstaller Setup writes
; on the user's PC is signed here too, when it is built.
SignTool=thinkjetgpib
SignedUninstaller=yes
#endif

[Tasks]
Name: testpage; Description: "Print a Windows test page on the ThinkJet when Setup finishes"

[InstallDelete]
; What --configure extracted last time; it extracts this build's copy again.
Type: filesandordirs; Name: "{app}\driver"
Type: filesandordirs; Name: "{app}\scripts"

[Files]
Source: "{#StageDir}\{#Exe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoDir}\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "{#RepoDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion

[UninstallDelete]
Type: filesandordirs; Name: "{app}\driver"
Type: filesandordirs; Name: "{app}\scripts"
Type: dirifempty; Name: "{app}"

[Code]
const
  NiVisaUrl = 'https://www.ni.com/en/support/downloads/drivers/download.ni-visa.html';
  { ThinkJetGpib.exe --check: 0 NI-VISA found, 3 not found. }
  CheckVisaMissing = 3;
  { Setup's exit code when the files were installed but the printer could not be set up. }
  ConfigureFailedExitCode = 10;

var
  AddressPage: TInputQueryWizardPage;
  ListenOnlyBox: TNewCheckBox;
  ConfigureOutput, Warnings: String;
  ConfigureFailed: Boolean;

function DataDir: String;
begin
  Result := ExpandConstant('{commonappdata}\ThinkJetGpib');
end;

{ ---------------------------------------------------------------- NI-VISA, before anything }

function InitializeSetup: Boolean;
var
  Code, Ignored: Integer;
begin
  Result := True;
  ExtractTemporaryFile('{#Exe}');
  if not Exec(ExpandConstant('{tmp}\{#Exe}'), '--check', ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    { --configure checks again, and says so, so this is not a reason to stop. }
    Log('The NI-VISA check could not be run: ' + SysErrorMessage(Code));
    Exit;
  end;
  Log('NI-VISA check: exit ' + IntToStr(Code));
  if Code <> CheckVisaMissing then Exit;

  Result := False;
  if WizardSilent then
    Log('Stopping: NI-VISA is not installed.')
  else if SuppressibleMsgBox('The ThinkJet is driven over GPIB through NI-VISA, and this PC does not have it ' +
      '(visa32.dll was not found).' + #13#10#13#10 +
      'Install NI-VISA and NI-488.2, then run Setup again. NI''s installers need administrator rights and ' +
      'usually a restart.' + #13#10#13#10 + 'Open NI''s download page now?', mbError, MB_YESNO, IDNO) = IDYES then
    ShellExec('open', NiVisaUrl, '', '', SW_SHOWNORMAL, ewNoWait, Ignored);
end;

{ ---------------------------------------------------------------- the GPIB address }

{ The address in the current bridge.ini (Resource=GPIB0::5::INSTR), so an upgrade offers the one in use. }
function ExistingAddress: String;
var
  Lines: TArrayOfString;
  I, P: Integer;
  Line: String;
begin
  Result := '5';
  if not LoadStringsFromFile(DataDir + '\bridge.ini', Lines) then Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if CompareText(Copy(Line, 1, 9), 'Resource=') <> 0 then Continue;
    Line := Trim(Copy(Line, 10, Length(Line)));
    if CompareText(Copy(Line, 1, 4), 'GPIB') <> 0 then Exit;
    P := Pos('::', Line);
    if P = 0 then Exit;
    Line := Copy(Line, P + 2, Length(Line));
    P := Pos('::', Line);
    if P > 0 then Line := Copy(Line, 1, P - 1);
    if StrToIntDef(Line, -1) >= 0 then Result := Line;
    Exit;
  end;
end;

{ ListenOnly in the current bridge.ini, so an upgrade keeps it. }
function ExistingListenOnly: Boolean;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if not LoadStringsFromFile(DataDir + '\bridge.ini', Lines) then Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if CompareText(Trim(Lines[I]), 'ListenOnly=true') = 0 then Result := True;
end;

function Address: String;
begin
  Result := Trim(AddressPage.Values[0]);
end;

function ValidAddress(const Value: String): Boolean;
var
  N: Integer;
begin
  N := StrToIntDef(Trim(Value), -1);
  Result := (N >= 0) and (N <= 30);
end;

procedure InitializeWizard;
var
  Initial: String;
  Note: TNewStaticText;
begin
  Initial := Trim(ExpandConstant('{param:ADDRESS|}'));
  if Initial = '' then
    Initial := ExistingAddress;

  AddressPage := CreateInputQueryPage(wpLicense, 'The printer',
    'What is the HP 2225''s GPIB address?',
    'The ThinkJet''s primary address is set by the switches on its back panel. The bridge service sends ' +
    'print jobs to that address through NI-VISA.' + #13#10#13#10 +
    'You can change it later in ' + DataDir + '\bridge.ini (then restart the ThinkJet GPIB Print Bridge service), ' +
    'or by running Setup again.');
  AddressPage.Add('GPIB primary address (0 to 30):', False);
  AddressPage.Values[0] := Initial;

  ListenOnlyBox := TNewCheckBox.Create(AddressPage);
  ListenOnlyBox.Parent := AddressPage.Surface;
  ListenOnlyBox.Top := AddressPage.Edits[0].Top + AddressPage.Edits[0].Height + ScaleY(10);
  ListenOnlyBox.Width := AddressPage.SurfaceWidth;
  ListenOnlyBox.Height := ScaleY(17);
  ListenOnlyBox.Caption := 'The printer is set to &listen only (its Listen Always switch is on)';
  Initial := Trim(ExpandConstant('{param:LISTENONLY|}'));
  if Initial = '' then
    ListenOnlyBox.Checked := ExistingListenOnly
  else
    ListenOnlyBox.Checked := Initial = '1';

  Note := TNewStaticText.Create(AddressPage);
  Note.Parent := AddressPage.Surface;
  Note.Left := ScaleX(17);
  Note.Top := ListenOnlyBox.Top + ListenOnlyBox.Height + ScaleY(2);
  Note.Width := AddressPage.SurfaceWidth - Note.Left;
  Note.AutoSize := False;
  Note.WordWrap := True;
  Note.Caption := 'It then has no address of its own. Enter any address that no instrument on the bus uses; ' +
    'the PC needs one to send to.';
  Note.AdjustHeight;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = AddressPage.ID) and (ExpandConstant('{param:ADDRESS|}') <> '') and ValidAddress(Address);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = AddressPage.ID) and not ValidAddress(Address) then
  begin
    MsgBox('Enter a GPIB primary address from 0 to 30.', mbError, MB_OK);
    Result := False;
  end;
end;

{ A silent install has no page to correct a bad /ADDRESS= on, so it stops before changing anything. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  if not ValidAddress(Address) then
  begin
    Result := 'The GPIB address "' + Address + '" is not a number from 0 to 30.';
    Exit;
  end;

  { An upgrade: the service runs the program Setup is about to replace. --configure replaces the service,
    printer and driver afterwards. }
  if RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\{#ServiceName}') then
  begin
    Log('Stopping the {#ServiceName} service for the upgrade.');
    Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -Command "$s = Get-Service {#ServiceName} -ErrorAction SilentlyContinue; ' +
      'if ($s -and $s.Status -ne ''Stopped'') { Stop-Service {#ServiceName} -Force; $s.WaitForStatus(''Stopped'', ''00:00:30'') }; ' +
      'Get-Process {#ServiceName} -ErrorAction SilentlyContinue | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue; ' +
      '$s = Get-Service {#ServiceName} -ErrorAction SilentlyContinue; if ($s -and $s.Status -ne ''Stopped'') { exit 1 }; exit 0"',
      '', SW_HIDE, ewWaitUntilTerminated, Code);
    if Code <> 0 then
      Log('The service did not stop; Setup may report the program as in use.')
    else
      Log('Service stopped.');
  end;
end;

{ ---------------------------------------------------------------- after the files: set up Windows }

procedure OnConfigureLine(const S: String; const Error, FirstLine: Boolean);
var
  Line: String;
begin
  Log(S);
  ConfigureOutput := ConfigureOutput + S + #13#10;
  Line := Trim(S);
  if Copy(Line, 1, 4) = '==> ' then
    WizardForm.FilenameLabel.Caption := Copy(Line, 5, Length(Line))
  else if Copy(Line, 1, 8) = 'Warning:' then
    Warnings := Warnings + #13#10 + Line;
end;

{ The last lines of the output, which say what went wrong. }
function Tail(const Text: String; Count: Integer): String;
var
  Lines: TStringList;
  I, First: Integer;
begin
  Lines := TStringList.Create;
  try
    Lines.Text := Text;
    First := Lines.Count - Count;
    if First < 0 then First := 0;
    Result := '';
    for I := First to Lines.Count - 1 do
      Result := Result + Lines[I] + #13#10;
  finally
    Lines.Free;
  end;
end;

procedure Configure;
var
  Params: String;
  Code: Integer;
begin
  Params := '--configure --quiet --address ' + Address;
  if ListenOnlyBox.Checked then
    Params := Params + ' --listen-only'
  else
    Params := Params + ' --no-listen-only';
  if WizardIsTaskSelected('testpage') then
    Params := Params + ' --test-page'
  else
    Params := Params + ' --no-test-page';

  WizardForm.StatusLabel.Caption := 'Installing the driver, the printer and the print bridge service...';
  WizardForm.FilenameLabel.Caption := '';
  Log('Running {#Exe} ' + Params);
  ConfigureOutput := '';
  Warnings := '';
  if not ExecAndLogOutput(ExpandConstant('{app}\{#Exe}'), Params, ExpandConstant('{app}'), SW_HIDE,
      ewWaitUntilTerminated, Code, @OnConfigureLine) then
  begin
    ConfigureOutput := ConfigureOutput + '{#Exe} could not be run: ' + SysErrorMessage(Code) + #13#10;
    Code := -1;
  end;
  Log('{#Exe} --configure: exit ' + IntToStr(Code));
  ForceDirectories(DataDir);
  SaveStringToFile(DataDir + '\setup.log', ConfigureOutput, False);

  ConfigureFailed := Code <> 0;
  if ConfigureFailed and not WizardSilent then
    MsgBox('Setup installed the files, but could not set up the printer:' + #13#10#13#10 +
      Tail(ConfigureOutput, 12) + #13#10 +
      'The whole output is in ' + DataDir + '\setup.log. Fix the cause and run Setup again.', mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    Configure;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Summary: String;
begin
  if CurPageID <> wpFinished then Exit;

  if ConfigureFailed then
    Summary := 'The printer is NOT set up: see ' + DataDir + '\setup.log, fix the cause and run Setup again.'
  else
  begin
    Summary := 'The printer "HP 2225 ThinkJet" is ready, ';
    if ListenOnlyBox.Checked then
      Summary := Summary + 'in listen only mode (the PC sends to GPIB address ' + Address + ').'
    else
      Summary := Summary + 'at GPIB address ' + Address + '.';
    Summary := Summary + #13#10 + 'Settings and log: ' + DataDir;
    if Warnings <> '' then
      Summary := Summary + #13#10 + Warnings;
  end;
  WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + Summary;
  WizardForm.FinishedLabel.AdjustHeight;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if ConfigureFailed then
    Result := ConfigureFailedExitCode;
end;

{ ---------------------------------------------------------------- uninstalling }

{ Before the files go, while the program that knows how is still there: the service, printer, port,
  driver and driver-store packages, the signing certificate, and the settings and logs. Its output goes to
  the uninstall log (OnLog nil). }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if not FileExists(ExpandConstant('{app}\{#Exe}')) then Exit;
  Log('Running {#Exe} --unconfigure');
  if ExecAndLogOutput(ExpandConstant('{app}\{#Exe}'), '--unconfigure --quiet', ExpandConstant('{app}'), SW_HIDE,
      ewWaitUntilTerminated, Code, nil) then
    Log('{#Exe} --unconfigure: exit ' + IntToStr(Code))
  else
    Log('{#Exe} --unconfigure could not be run: ' + SysErrorMessage(Code));
end;
