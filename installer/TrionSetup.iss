; ============================================================
;  Trion Control Panel — Inno Setup 6.7
;  Compact 540×420, single-page wizard, stock colors
;  Code-signed with installer\certs\TrionCodeSign.cer
;
;  Installs Trion Control Panel for Windows: Trion.Web (self-contained, no .NET
;  runtime needed) as the "TrionWeb" Windows service on http://localhost:57001,
;  and Trion.exe, its window (WebView2, tray icon, notifications). Program Files,
;  so it needs admin rights. Trion.Web keeps its data in its own folder (settings,
;  modules, portable MySQL, repacks) and updates itself from signed releases, so
;  this installer is only for the first install (and repairs).
;
;  It replaces Trion Desktop (the WPF app, retired). An old per-user Desktop
;  install is detected: its Trion.Desktop.exe becomes a copy of Trion.exe, so its
;  shortcuts and its self-updater (which runs this installer with /update=1 and
;  then starts that exe) open the new app. Its data stays where it is.
; ============================================================

#define AppName       "Trion Control Panel"
; AppVersion and SourceDir are injected by build-installer.ps1:
;   ISCC /DSourceDir="C:\...\dist\TrionWeb-X-windows" /DAppVersion=X.X.X.X TrionSetup.iss
#ifndef AppVersion
  #define AppVersion   "0.5.0.44"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\TrionWeb-" + AppVersion + "-windows"
#endif
#define AppPublisher  "FlyingPhoenix"
#define AppExeName    "Trion.exe"
#define ServiceName   "TrionWeb"
#define ServiceUrl    "http://localhost:57001"
#define AppURL        "https://github.com/Trion-Control-Panel/TrionControlPanel"
#define AppSupportURL "https://github.com/Trion-Control-Panel/TrionControlPanel"
; The retired Trion Desktop's AppId (a per-user install in %APPDATA%\Trion)
#define OldDesktopId  "{F3A2D1B0-7C4E-4F8A-9B5C-2E6D3A1F8E7D}"

[Setup]
AppId                              = {{7E1C4B2A-5D93-4F6E-A8B0-3C2D9E4F1A6B}
AppName                            = {#AppName}
AppVersion                         = {#AppVersion}
AppPublisher                       = {#AppPublisher}
AppPublisherURL                    = {#AppURL}
AppSupportURL                      = {#AppSupportURL}
AppUpdatesURL                      = {#AppURL}
DefaultDirName                     = {autopf}\Trion
DefaultGroupName                   = {#AppName}
DisableProgramGroupPage            = yes
PrivilegesRequired                 = admin
ArchitecturesAllowed               = x64compatible
ArchitecturesInstallIn64BitMode    = x64compatible
CloseApplications                  = no
OutputDir                          = ..\Build
OutputBaseFilename                 = TrionSetup-{#AppVersion}
SetupIconFile                      = ..\res\icons\trion-logo\trion.ico
WizardImageFile                    = Assets\WizardSidebar.bmp
WizardSmallImageFile               = Assets\WizardSmall.bmp
Compression                        = lzma2/ultra64
SolidCompression                   = yes
; LZMA2 in several threads (one block each) in a process of its own: the build machine's cores, not one
LZMANumBlockThreads                = 4
LZMAUseSeparateProcess             = yes
WizardStyle                        = modern
WizardSizePercent                  = 100
ShowLanguageDialog                 = no
UninstallDisplayIcon               = {app}\{#AppExeName}
UninstallDisplayName               = {#AppName}
VersionInfoVersion                 = {#AppVersion}
VersionInfoCompany                 = {#AppPublisher}
VersionInfoDescription             = {#AppName} Installer
VersionInfoProductName             = {#AppName}
VersionInfoProductVersion          = {#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german";  MessagesFile: "compiler:Languages\German.isl"

[Files]
; Everything package-trion-web.ps1 staged (Trion.Web, updater\, Trion.exe) but the settings file
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "appsettings.json"; Flags: ignoreversion recursesubdirs createallsubdirs
; The user's settings survive a reinstall
Source: "{#SourceDir}\appsettings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "certs\TrionCodeSign.cer"; DestDir: "{tmp}"; Flags: ignoreversion deleteafterinstall skipifsourcedoesntexist

[Icons]
Name: "{group}\{#AppName}";           Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}";     Filename: "{app}\{#AppExeName}"

[Run]
Filename: "certutil.exe"; Parameters: "-addstore TrustedPublisher ""{tmp}\TrionCodeSign.cer"""; Flags: runhidden waituntilterminated skipifdoesntexist; StatusMsg: "Trusting Trion certificate..."
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName,'&','&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
Filename: "{#AppSupportURL}"; Description: "Support Trion development"; Flags: postinstall skipifsilent shellexec unchecked

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM ""{#AppExeName}"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopWindow"
Filename: "sc.exe"; Parameters: "stop {#ServiceName}"; Flags: runhidden waituntilterminated; RunOnceId: "StopService"
Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""(Get-Service {#ServiceName} -ErrorAction SilentlyContinue).WaitForStatus('Stopped','00:00:30')"""; Flags: runhidden waituntilterminated; RunOnceId: "WaitService"
Filename: "sc.exe"; Parameters: "delete {#ServiceName}"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteService"
Filename: "taskkill.exe"; Parameters: "/IM Trion.Agent.exe /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopAgent"
Filename: "certutil.exe"; Parameters: "-delstore TrustedPublisher ""CN=FlyingPhoenix Code Signing"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveCert"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\logs"
Type: filesandordirs; Name: "{app}\Logs"

; ============================================================
;  [Code]
;
;  Page flow:
;    [OptionsPage]  ←  our custom page (replaces 4 default wizard pages)
;    [wpInstalling] ←  default progress bar
;    [wpFinished]   ←  custom completion message + support link
; ============================================================
[Code]

var
  UpdateMode:    Boolean;
  AutoUpdate:    Boolean;
  OldDesktop:    Boolean;
  DeleteAllData: Boolean;
  OptionsPage:   TWizardPage;
  DirEditCtrl:   TNewEdit;
  DeskIconChk:   TNewCheckBox;
  StartMenuChk:  TNewCheckBox;
  AutoStartChk:  TNewCheckBox;
  TakeoverChk:   TNewCheckBox;
  DownloadPage:  TDownloadWizardPage;

// ── Helpers ───────────────────────────────────────────────────────────────────
procedure OpenUrl(Url: String);
var Code: Integer;
begin
  ShellExec('open', Url, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure SupportLinkClick(Sender: TObject);
begin
  OpenUrl('{#AppSupportURL}');
end;

function CompareVersionStr(V1, V2: String): Integer;
var P, N1, N2: Integer; S1, S2: String;
begin
  Result := 0;
  repeat
    P := Pos('.', V1);
    if P > 0 then begin S1 := Copy(V1,1,P-1); V1 := Copy(V1,P+1,Length(V1)); end
             else begin S1 := V1; V1 := ''; end;
    P := Pos('.', V2);
    if P > 0 then begin S2 := Copy(V2,1,P-1); V2 := Copy(V2,P+1,Length(V2)); end
             else begin S2 := V2; V2 := ''; end;
    if S1 = '' then N1 := 0 else N1 := StrToInt(S1);
    if S2 = '' then N2 := 0 else N2 := StrToInt(S2);
    if N1 > N2 then begin Result :=  1; Break; end;
    if N1 < N2 then begin Result := -1; Break; end;
  until (V1 = '') and (V2 = '');
end;

function RunHidden(const Exe, Params: String): Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then Result := -1;
end;

// ── The TrionWeb service ──────────────────────────────────────────────────────
function ServiceExists(): Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\{#ServiceName}');
end;

// Stops it and waits until it has (Trion.Web saves and closes its database connections)
procedure StopService();
begin
  if not ServiceExists() then Exit;
  RunHidden('sc.exe', 'stop {#ServiceName}');
  RunHidden('powershell.exe', '-NoProfile -Command "(Get-Service {#ServiceName} -ErrorAction SilentlyContinue).WaitForStatus(''Stopped'',''00:00:45'')"');
  // Trion stops its agent itself; one left behind by a crash would keep the agent folder's files locked
  RunHidden('taskkill.exe', '/IM Trion.Agent.exe /F');
end;

// Creates (or points again at this folder) and starts it: automatic start, LocalSystem, restarts after a crash
procedure InstallAndStartService();
var BinPath: String;
begin
  BinPath := '"\"' + ExpandConstant('{app}\Trion.Web.exe') + '\" --urls {#ServiceUrl}"';
  if ServiceExists() then
    RunHidden('sc.exe', 'config {#ServiceName} binPath= ' + BinPath + ' start= auto')
  else
    RunHidden('sc.exe', 'create {#ServiceName} binPath= ' + BinPath + ' start= auto DisplayName= "{#AppName}"');
  RunHidden('sc.exe', 'description {#ServiceName} "Trion Control Panel: WoW servers, modules and its web page on {#ServiceUrl}. Opened by Trion.exe."');
  RunHidden('sc.exe', 'failure {#ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000');
  RunHidden('sc.exe', 'start {#ServiceName}');
end;

// ── WebView2 runtime (Trion.exe's window) ─────────────────────────────────────
// Windows 11 and current Windows 10 have it; Windows Server and older Windows 10 may not.
function WebView2Installed(): Boolean;
var Version: String;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) or
     RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version))
    and (Version <> '') and (Version <> '0.0.0.0');
end;

function EnsureWebView2(): String;
var ResultCode: Integer;
begin
  Result := '';
  if WebView2Installed() then Exit;

  DownloadPage.Clear;
  DownloadPage.Add('https://go.microsoft.com/fwlink/p/?LinkId=2124703', 'MicrosoftEdgeWebview2Setup.exe', '');
  DownloadPage.SetText('Downloading the Microsoft Edge WebView2 Runtime...', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
    except
      Result := 'The Microsoft Edge WebView2 Runtime (for the Trion window) could not be downloaded. Check the internet connection and try again.';
      Exit;
    end;
  finally
    DownloadPage.Hide;
  end;

  if not Exec(ExpandConstant('{tmp}\MicrosoftEdgeWebview2Setup.exe'), '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
     or (ResultCode <> 0) then
    Result := 'The Microsoft Edge WebView2 Runtime could not be installed (exit code ' + IntToStr(ResultCode) + ').';
end;

// ── The retired Trion Desktop ─────────────────────────────────────────────────
// A folder that holds Trion Desktop: its program or its settings file
function IsDesktopDir(const Dir: String): Boolean;
begin
  Result := (Dir <> '') and (FileExists(AddBackslash(Dir) + 'Trion.Desktop.exe') or FileExists(AddBackslash(Dir) + 'Settings.db'));
end;

// Its setup installed it per user (HKCU, %APPDATA%\Trion) or, when chosen in its dialog, for all users (HKLM). This
// setup runs elevated, so HKCU can be an administrator's and not the user's who installed it: then every profile's
// AppData\Roaming\Trion is looked at too.
function OldDesktopDir(): String;
var
  Key:      String;
  Profiles: TArrayOfString;
  Profile:  String;
  I:        Integer;
begin
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#OldDesktopId}_is1';
  Result := '';
  if not (RegQueryStringValue(HKCU, Key, 'InstallLocation', Result) and IsDesktopDir(Result)) then
    if not (RegQueryStringValue(HKLM64, Key, 'InstallLocation', Result) and IsDesktopDir(Result)) then
      if not (RegQueryStringValue(HKLM32, Key, 'InstallLocation', Result) and IsDesktopDir(Result)) then
      begin
        Result := '';
        if RegGetSubkeyNames(HKLM64, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList', Profiles) then
          for I := 0 to GetArrayLength(Profiles) - 1 do
            if (Result = '') and RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\' + Profiles[I],
                                                     'ProfileImagePath', Profile) then
            begin
              StringChangeEx(Profile, '%SystemDrive%', ExpandConstant('{sd}'), True);
              if IsDesktopDir(AddBackslash(Profile) + 'AppData\Roaming\Trion') then
                Result := AddBackslash(Profile) + 'AppData\Roaming\Trion';
            end;
      end;
  Result := RemoveBackslashUnlessRoot(Result);
end;

// This Trion has run before here (set up, or asked about Trion Desktop already): nothing to take over then
function TrionAlreadyHere(): Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\settings.db')) or FileExists(ExpandConstant('{app}\trion-db.json')) or
            FileExists(ExpandConstant('{app}\desktop-takeover.done.json'));
end;

// A note for Trion's setup wizard, which shows what Trion Desktop has and moves what the user keeps (DesktopTakeover)
procedure WriteTakeoverNote();
var Dir: String;
begin
  Dir := OldDesktopDir();
  if (Dir = '') or TrionAlreadyHere() then Exit;
  StringChangeEx(Dir, '\', '\\', True);
  StringChangeEx(Dir, '"', '\"', True);
  SaveStringToFile(ExpandConstant('{app}\desktop-takeover.json'), '{"path": "' + Dir + '"}', False);
end;

// Its exe becomes the new window, so its shortcuts and its own updater (which starts it after running this
// installer) open Trion Control Panel; Trion.exe finds the service from anywhere. Its data is left alone.
procedure PointOldDesktopHere();
var Dir: String; ResultCode: Integer;
begin
  Dir := OldDesktopDir();
  if (Dir = '') or not FileExists(Dir + '\Trion.Desktop.exe') then Exit;
  Exec('taskkill.exe', '/IM "Trion.Desktop.exe" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  CopyFile(ExpandConstant('{app}\{#AppExeName}'), Dir + '\Trion.Desktop.exe', False);
end;

// ── Base setup — applied once at form creation ────────────────────────────────
procedure ApplyBaseTheme();
begin
  WizardForm.Font.Name := 'Segoe UI';
  WizardForm.Font.Size := 9;

  // Hide IS6 default page-name labels and BMP images — replaced by custom header
  WizardForm.PageNameLabel.Visible        := False;
  WizardForm.PageDescriptionLabel.Visible := False;
  WizardForm.WizardBitmapImage.Visible    := False;
  WizardForm.WizardBitmapImage2.Visible   := False;

  // Remove Win95-style bevel separators
  WizardForm.Bevel.Visible  := False;
  WizardForm.Bevel1.Visible := False;
end;

// ── Persistent brand strip inside MainPanel ───────────────────────────────────
//   [TRION]  [Control Panel]   — shown on every page, no step-title clutter
procedure BuildBrandHeader();
var
  TrionLbl:   TLabel;
  SubLbl:     TLabel;
  BottomLine: TPanel;
begin
  TrionLbl            := TLabel.Create(WizardForm);
  TrionLbl.Parent     := WizardForm.MainPanel;
  TrionLbl.Caption    := 'TRION';
  TrionLbl.Font.Name  := 'Segoe UI';
  TrionLbl.Font.Size  := 13;
  TrionLbl.Font.Style := [fsBold];
  TrionLbl.AutoSize   := True;
  TrionLbl.Left       := ScaleX(20);
  TrionLbl.Top        := ScaleY(14);

  SubLbl            := TLabel.Create(WizardForm);
  SubLbl.Parent     := WizardForm.MainPanel;
  SubLbl.Caption    := 'Control Panel';
  SubLbl.Font.Name  := 'Segoe UI';
  SubLbl.Font.Size  := 9;
  SubLbl.AutoSize   := True;
  SubLbl.Left       := ScaleX(80);
  SubLbl.Top        := ScaleY(18);

  // 1 px bottom border on the header strip
  BottomLine            := TPanel.Create(WizardForm);
  BottomLine.Parent     := WizardForm.MainPanel;
  BottomLine.Left       := 0;
  BottomLine.Width      := WizardForm.MainPanel.ClientWidth;
  BottomLine.Height     := 1;
  BottomLine.Top        := WizardForm.MainPanel.ClientHeight - 1;
  BottomLine.BevelOuter := bvNone;
end;

// ── Custom "Welcome + Options" page ──────────────────────────────────────────
// Inserted after wpWelcome (which is skipped).
// Replaces:  wpWelcome · wpSelectDir · wpSelectComponents · wpSelectTasks · wpReady
procedure BuildOptionsPage();
var
  PW:          Integer;
  Hero:        TPanel;
  AppNameLbl:  TLabel;
  VerLbl:      TLabel;
  TagLbl:      TLabel;
  Sep:         TPanel;
  DirLbl:      TLabel;
  OptLbl:      TLabel;
begin
  OptionsPage := CreateCustomPage(wpWelcome, '', '');
  PW := OptionsPage.SurfaceWidth;

  // ── Hero zone ─────────────────────────────────────────────────────────────
  Hero            := TPanel.Create(OptionsPage);
  Hero.Parent     := OptionsPage.Surface;
  Hero.Left       := 0;
  Hero.Top        := 0;
  Hero.Width      := PW;
  Hero.Height     := ScaleY(88);
  Hero.BevelOuter := bvNone;

  AppNameLbl            := TLabel.Create(OptionsPage);
  AppNameLbl.Parent     := Hero;
  AppNameLbl.Caption    := '{#AppName}';
  AppNameLbl.Font.Name  := 'Segoe UI';
  AppNameLbl.Font.Size  := 18;
  AppNameLbl.Font.Style := [fsBold];
  AppNameLbl.AutoSize   := True;
  AppNameLbl.Left       := ScaleX(24);
  AppNameLbl.Top        := ScaleY(16);

  VerLbl            := TLabel.Create(OptionsPage);
  VerLbl.Parent     := Hero;
  VerLbl.Caption    := 'v{#AppVersion}';
  VerLbl.Font.Name  := 'Segoe UI';
  VerLbl.Font.Size  := 9;
  VerLbl.AutoSize   := True;
  VerLbl.Left       := ScaleX(24);
  VerLbl.Top        := ScaleY(52);

  TagLbl            := TLabel.Create(OptionsPage);
  TagLbl.Parent     := Hero;
  if OldDesktop then
    TagLbl.Caption  := 'Replaces Trion Desktop (its data can be taken over)'
  else
    TagLbl.Caption  := 'WoW emulator management suite';
  TagLbl.Font.Name  := 'Segoe UI';
  TagLbl.Font.Size  := 9;
  TagLbl.AutoSize   := True;
  TagLbl.Left       := ScaleX(100);
  TagLbl.Top        := ScaleY(53);

  // ── 1 px separator ────────────────────────────────────────────────────────
  Sep            := TPanel.Create(OptionsPage);
  Sep.Parent     := OptionsPage.Surface;
  Sep.Left       := 0;
  Sep.Top        := ScaleY(88);
  Sep.Width      := PW;
  Sep.Height     := 1;
  Sep.BevelOuter := bvNone;

  // ── Install location ──────────────────────────────────────────────────────
  DirLbl            := TLabel.Create(OptionsPage);
  DirLbl.Parent     := OptionsPage.Surface;
  DirLbl.Caption    := 'Install location (Trion keeps its servers and data here too)';
  DirLbl.Font.Name  := 'Segoe UI';
  DirLbl.Font.Size  := 9;
  DirLbl.AutoSize   := True;
  DirLbl.Left       := ScaleX(24);
  DirLbl.Top        := ScaleY(104);

  DirEditCtrl            := TNewEdit.Create(OptionsPage);
  DirEditCtrl.Parent     := OptionsPage.Surface;
  DirEditCtrl.Left       := ScaleX(24);
  DirEditCtrl.Top        := ScaleY(120);
  DirEditCtrl.Width      := PW - ScaleX(48);
  DirEditCtrl.Height     := ScaleY(24);
  DirEditCtrl.Text       := WizardDirValue();
  DirEditCtrl.Font.Name  := 'Segoe UI';
  DirEditCtrl.Font.Size  := 9;

  // ── Options ───────────────────────────────────────────────────────────────
  OptLbl            := TLabel.Create(OptionsPage);
  OptLbl.Parent     := OptionsPage.Surface;
  OptLbl.Caption    := 'Options';
  OptLbl.Font.Name  := 'Segoe UI';
  OptLbl.Font.Size  := 9;
  OptLbl.AutoSize   := True;
  OptLbl.Left       := ScaleX(24);
  OptLbl.Top        := ScaleY(160);

  DeskIconChk              := TNewCheckBox.Create(OptionsPage);
  DeskIconChk.Parent       := OptionsPage.Surface;
  DeskIconChk.Caption      := 'Create a desktop shortcut';
  DeskIconChk.Left         := ScaleX(24);
  DeskIconChk.Top          := ScaleY(178);
  DeskIconChk.Width        := PW - ScaleX(48);
  DeskIconChk.Height       := ScaleY(20);
  DeskIconChk.Checked      := True;

  StartMenuChk             := TNewCheckBox.Create(OptionsPage);
  StartMenuChk.Parent      := OptionsPage.Surface;
  StartMenuChk.Caption     := 'Add to Start Menu';
  StartMenuChk.Left        := ScaleX(24);
  StartMenuChk.Top         := ScaleY(202);
  StartMenuChk.Width       := PW - ScaleX(48);
  StartMenuChk.Height      := ScaleY(20);
  StartMenuChk.Checked     := True;

  AutoStartChk             := TNewCheckBox.Create(OptionsPage);
  AutoStartChk.Parent      := OptionsPage.Surface;
  AutoStartChk.Caption     := 'Start the Trion window with Windows (in the tray)';
  AutoStartChk.Left        := ScaleX(24);
  AutoStartChk.Top         := ScaleY(226);
  AutoStartChk.Width       := PW - ScaleX(48);
  AutoStartChk.Height      := ScaleY(20);
  AutoStartChk.Checked     := True;

  // Trion Desktop found: the setup wizard offers to take over its repacks, databases and game data
  TakeoverChk              := TNewCheckBox.Create(OptionsPage);
  TakeoverChk.Parent       := OptionsPage.Surface;
  TakeoverChk.Caption      := 'Take over Trion Desktop''s repacks, databases and game data';
  TakeoverChk.Left         := ScaleX(24);
  TakeoverChk.Top          := ScaleY(250);
  TakeoverChk.Width        := PW - ScaleX(48);
  TakeoverChk.Height       := ScaleY(20);
  TakeoverChk.Checked      := True;
  TakeoverChk.Visible      := OldDesktop;
end;

// ── Finished page — custom completion content ─────────────────────────────────
procedure BuildFinishedPage();
var
  BaseLeft:  Integer;
  BaseTop:   Integer;
  PageWidth: Integer;
  SepPanel:  TPanel;
  HeartLbl:  TLabel;
  SubLbl:    TLabel;
  LinkLbl:   TLabel;
begin
  // Override IS6's generic finished text
  WizardForm.FinishedHeadingLabel.Caption    := 'Installation complete!';
  WizardForm.FinishedHeadingLabel.Font.Size  := 16;
  WizardForm.FinishedHeadingLabel.Font.Style := [fsBold];
  WizardForm.FinishedLabel.Caption :=
    '{#AppName} {#AppVersion} was installed and runs as a Windows service.' + #13#10 +
    'Open it with the Trion icon (Start Menu, desktop or tray).';
  WizardForm.FinishedLabel.Font.Size  := 9;

  // Support / donate section below the RunList
  BaseLeft  := WizardForm.FinishedLabel.Left;
  PageWidth := WizardForm.FinishedPage.ClientWidth - BaseLeft * 2;
  BaseTop   := WizardForm.RunList.Top + WizardForm.RunList.Height + 20;

  SepPanel            := TPanel.Create(WizardForm);
  SepPanel.Parent     := WizardForm.FinishedPage;
  SepPanel.Left       := BaseLeft;
  SepPanel.Top        := BaseTop;
  SepPanel.Width      := PageWidth;
  SepPanel.Height     := 1;
  SepPanel.BevelOuter := bvNone;

  BaseTop := BaseTop + 14;

  HeartLbl            := TLabel.Create(WizardForm);
  HeartLbl.Parent     := WizardForm.FinishedPage;
  HeartLbl.Caption    := #$2665 + '  Support Trion';
  HeartLbl.Font.Name  := 'Segoe UI';
  HeartLbl.Font.Size  := 10;
  HeartLbl.Font.Style := [fsBold];
  HeartLbl.AutoSize   := True;
  HeartLbl.Left       := BaseLeft;
  HeartLbl.Top        := BaseTop;
  HeartLbl.Cursor     := crHand;
  HeartLbl.OnClick    := @SupportLinkClick;

  BaseTop := BaseTop + 22;

  SubLbl            := TLabel.Create(WizardForm);
  SubLbl.Parent     := WizardForm.FinishedPage;
  SubLbl.Caption    := 'Enjoying Trion? Support continued development:';
  SubLbl.Font.Name  := 'Segoe UI';
  SubLbl.Font.Size  := 9;
  SubLbl.AutoSize   := True;
  SubLbl.Left       := BaseLeft;
  SubLbl.Top        := BaseTop;

  BaseTop := BaseTop + 18;

  LinkLbl            := TLabel.Create(WizardForm);
  LinkLbl.Parent     := WizardForm.FinishedPage;
  LinkLbl.Caption    := 'github.com/Trion-Control-Panel/TrionControlPanel';
  LinkLbl.Font.Name  := 'Segoe UI';
  LinkLbl.Font.Size  := 9;
  LinkLbl.Font.Style := [fsUnderline];
  LinkLbl.AutoSize   := True;
  LinkLbl.Cursor     := crHand;
  LinkLbl.Left       := BaseLeft;
  LinkLbl.Top        := BaseTop;
  LinkLbl.OnClick    := @SupportLinkClick;
end;

// ── Update-mode: slim 460×80 progress-only window ────────────────────────────
// /update=1 (the old Trion Desktop's updater moving to this app) or an in-place upgrade
procedure SetupUpdateModeUI();
var W, H: Integer;
begin
  W := ScaleX(460);
  H := ScaleY(80);
  WizardForm.Caption      := 'Updating Trion Control Panel...';
  WizardForm.ClientWidth  := W;
  WizardForm.ClientHeight := H;
  WizardForm.Position     := poScreenCenter;
  WizardForm.MainPanel.Visible    := False;
  WizardForm.Bevel.Visible        := False;
  WizardForm.Bevel1.Visible       := False;
  WizardForm.BackButton.Visible   := False;
  WizardForm.NextButton.Visible   := False;
  WizardForm.CancelButton.Visible := False;
  WizardForm.InnerPage.Left   := 0;
  WizardForm.InnerPage.Top    := 0;
  WizardForm.InnerPage.Width  := W;
  WizardForm.InnerPage.Height := H;
  WizardForm.StatusLabel.Left       := ScaleX(16);
  WizardForm.StatusLabel.Top        := ScaleY(10);
  WizardForm.StatusLabel.Width      := W - ScaleX(32);
  WizardForm.StatusLabel.Font.Size  := 9;
  WizardForm.StatusLabel.Caption    := 'Updating Trion Control Panel...';
  WizardForm.ProgressGauge.Left     := ScaleX(16);
  WizardForm.ProgressGauge.Top      := ScaleY(38);
  WizardForm.ProgressGauge.Width    := W - ScaleX(32);
  WizardForm.ProgressGauge.Height   := ScaleY(20);
  WizardForm.FilenameLabel.Visible  := False;
end;

// ── Wizard event hooks ────────────────────────────────────────────────────────

procedure InitializeWizard();
begin
  // Created unconditionally: PrepareToInstall fetches the WebView2 runtime in update mode too
  DownloadPage := CreateDownloadPage(
    'Downloading Prerequisites',
    'Please wait while Setup downloads and installs the Microsoft Edge WebView2 Runtime.',
    nil);

  UpdateMode := (ExpandConstant('{param:update|0}') = '1') or AutoUpdate;

  if UpdateMode then
  begin
    SetupUpdateModeUI();
    Exit;
  end;

  // Compact modern form: 540 × 420 — no sidebar, no wizard-step chrome
  WizardForm.ClientWidth  := ScaleX(540);
  WizardForm.ClientHeight := ScaleY(420);
  WizardForm.Position     := poScreenCenter;

  ApplyBaseTheme();
  BuildBrandHeader();
  BuildOptionsPage();
  BuildFinishedPage();

  WizardForm.NextButton.Caption := 'Install';
  WizardForm.BackButton.Enabled := False;
end;

// Skip all standard pages — only show OptionsPage → wpInstalling → wpFinished
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  if UpdateMode then
    Result := (PageID <> wpInstalling)
  else
    Result := (PageID = wpWelcome)          or
              (PageID = wpSelectDir)        or
              (PageID = wpSelectComponents) or
              (PageID = wpSelectTasks)      or
              (PageID = wpReady);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if UpdateMode then Exit;

  if CurPageID = OptionsPage.ID then
  begin
    WizardForm.NextButton.Caption   := 'Install';
    WizardForm.BackButton.Enabled   := False;
    WizardForm.CancelButton.Visible := True;
  end
  else if CurPageID = wpInstalling then
  begin
    WizardForm.BackButton.Enabled   := False;
    WizardForm.CancelButton.Enabled := False;
  end
  else if CurPageID = wpFinished then
  begin
    WizardForm.NextButton.Caption   := 'Finish';
    WizardForm.BackButton.Visible   := False;
    WizardForm.CancelButton.Visible := False;
  end;
end;

// Validate options page and push user choices back into IS6's internal state
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  // OptionsPage is nil in update mode (BuildOptionsPage is never called)
  if (OptionsPage = nil) or (CurPageID <> OptionsPage.ID) then Exit;

  if Trim(DirEditCtrl.Text) = '' then
  begin
    MsgBox('Please enter an installation folder.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  // Sync install dir to IS6's internal DirEdit
  WizardForm.DirEdit.Text := DirEditCtrl.Text;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // Before the service starts, so its setup wizard finds the note (a silent update from Trion Desktop: always)
    // (nested: TakeoverChk does not exist in update mode, and Pascal Script may evaluate both sides of an and)
    if OldDesktop then
    begin
      if UpdateMode then
      begin
        if not AutoUpdate then WriteTakeoverNote();
      end
      else if TakeoverChk.Checked then
        WriteTakeoverNote();
    end;
    InstallAndStartService();
    if OldDesktop then PointOldDesktopHere();

    // Start with Windows: the same Run value Trion.exe's own tray menu switches (a silent update sets it only
    // for someone coming from Trion Desktop, else it keeps what the user chose in the tray menu)
    if (UpdateMode and OldDesktop) or ((not UpdateMode) and AutoStartChk.Checked) then
      RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Trion',
                          '"' + ExpandConstant('{app}\{#AppExeName}') + '" --tray');

    if not UpdateMode then
    begin
      // [Icons] always creates all three; the unwanted ones go here (CheckItem is not callable from Pascal Script)
      if not DeskIconChk.Checked then
        DeleteFile(ExpandConstant('{autodesktop}\{#AppName}.lnk'));
      if not StartMenuChk.Checked then
      begin
        DeleteFile(ExpandConstant('{group}\{#AppName}.lnk'));
        DeleteFile(ExpandConstant('{group}\Uninstall {#AppName}.lnk'));
      end;
    end;
  end;

  // Update mode: no UI interaction — close once everything is done
  if UpdateMode and (CurStep = ssDone) then WizardForm.Close();
end;

// ── Detect existing install: upgrade / repair / downgrade guard ───────────────
function InitializeSetup(): Boolean;
var
  InstalledVersion: String;
  Cmp:             Integer;
begin
  Result     := True;
  OldDesktop := OldDesktopDir() <> '';

  // UpdateMode global is set in InitializeWizard which runs later; check param directly.
  if ExpandConstant('{param:update|0}') = '1' then Exit;

  if not RegQueryStringValue(HKLM,
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E1C4B2A-5D93-4F6E-A8B0-3C2D9E4F1A6B}_is1',
        'DisplayVersion', InstalledVersion) then Exit;

  Cmp := CompareVersionStr(InstalledVersion, '{#AppVersion}');

  if Cmp = 0 then
    Result := MsgBox(
      '{#AppName} ' + InstalledVersion + ' is already installed.' + #13#10 + #13#10 +
      'Do you want to repair or reinstall it?',
      mbConfirmation, MB_YESNO) = IDYES
  else if Cmp < 0 then
    // Older version installed (Trion updates itself, so rare) - update in place with the slim progress UI
    AutoUpdate := True
  else
  begin
    MsgBox(
      'A newer version (' + InstalledVersion + ') of {#AppName} is already installed.' + #13#10 +
      'This installer ({#AppVersion}) will not downgrade.',
      mbInformation, MB_OK);
    Result := False;
  end;
end;

// ── Uninstall: optionally wipe all of Trion's data from {app} ─────────────────
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir:   String;
  DataDirs: array[0..9] of String;
  I:        Integer;
begin
  if CurUninstallStep = usAppMutexCheck then
    // Suppressible, default No: a silent uninstall never deletes data
    DeleteAllData := SuppressibleMsgBox(
      'Do you want to delete all Trion data from the installation folder?' + #13#10 + #13#10 +
      'This includes:' + #13#10 +
      '  •  Settings, sign-in keys and modules' + #13#10 +
      '  •  Installed repacks and their game data' + #13#10 +
      '  •  The portable MySQL database (accounts, characters)' + #13#10 +
      '  •  The nginx / PHP web server' + #13#10 + #13#10 +
      'Choose No to keep them for a later install.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;

  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Trion');
    if not DeleteAllData then Exit;

    AppDir      := ExpandConstant('{app}');
    DataDirs[0] := AppDir + '\repacks';
    DataDirs[1] := AppDir + '\database';
    DataDirs[2] := AppDir + '\webserver';
    DataDirs[3] := AppDir + '\GameData';
    DataDirs[4] := AppDir + '\plugins';
    DataDirs[5] := AppDir + '\keys';
    DataDirs[6] := AppDir + '\uploads';
    DataDirs[7] := AppDir + '\servers';
    DataDirs[8] := AppDir + '\Data';
    DataDirs[9] := AppDir + '\cache';
    for I := 0 to 9 do
      if DirExists(DataDirs[I]) then DelTree(DataDirs[I], True, True, True);
    DeleteFile(AppDir + '\settings.db');
    DeleteFile(AppDir + '\trion-db.json');
    DeleteFile(AppDir + '\appsettings.json');
    RemoveDir(AppDir);
  end;
end;

// ── Stop what runs from {app} before overwriting files ───────────────────────
function PrepareToInstall(var NeedsRestart: Boolean): String;
var ResultCode: Integer;
begin
  Result := '';
  // The window runs from a copy in %LOCALAPPDATA%, so its file here is free: an update (/update=1, also run by
  // Trion itself as LocalSystem) leaves it open and it reconnects; an install from the wizard closes it
  if ExpandConstant('{param:update|0}') <> '1' then
    Exec('taskkill.exe', '/IM "{#AppExeName}" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  StopService();
  Exec('taskkill.exe', '/IM "Trion.Web.exe" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);

  Result := EnsureWebView2();
end;
