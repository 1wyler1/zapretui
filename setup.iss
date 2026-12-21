[Setup]
AppId={{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}
AppName=ZapretUI
#ifndef ReleaseVersion
#define ReleaseVersion "1.0.55"
#endif
AppVersion={#ReleaseVersion}
AppPublisher=1wyler1
DefaultDirName={autopf}\ZapretUI
DefaultGroupName=ZapretUI
OutputDir=installer
OutputBaseFilename=ZapretUI Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
AppMutex=Local\ZapretUI.8F4E2C91.Running
SetupIconFile=ZapretUI\Assets\app.ico
UninstallDisplayIcon={app}\ZapretUI-Sunset-v3.ico
DisableDirPage=yes
UsePreviousAppDir=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

#ifndef PublishRoot
#define PublishRoot "publish"
#endif
[Files]
Source: "{#PublishRoot}\*"; Excludes: "*-user.txt,*.backup,*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

Source: "ZapretUI\Assets\app.ico"; DestDir: "{app}"; DestName: "ZapretUI-Sunset-v3.ico"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{autoprograms}\Zapret UI.lnk"; Check: IsLegacyStartLink

[Icons]
Name: "{autoprograms}\ZapretUI"; Filename: "{app}\ZapretUI.exe"; IconFilename: "{app}\ZapretUI-Sunset-v3.ico"; AppUserModelID: "1wyler1.ZapretUI"; WorkingDir: "{app}"
Name: "{group}\Удалить Zapret UI"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\ZapretUI.exe"; WorkingDir: "{app}"; Description: "Запустить Zapret UI"; Flags: nowait postinstall skipifsilent runasoriginaluser

Filename: "{app}\ZapretUI.exe"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: RestartAfterUpdate

[UninstallDelete]
Type: files; Name: "{app}\upgrade-from.txt"
Type: files; Name: "{app}\previous-install.txt"

[Code]
var
  PreviousVersion, PreviousFolder, RegisteredVersion: String;
  ProbeExtracted: Boolean;
  ProtectedFolder: String;
  LauncherChoice: TInputOptionWizardPage;
  LauncherDir: TInputDirWizardPage;

function SameFolder(A, B: String): Boolean;
begin
  Result := (A <> '') and (B <> '') and
    (CompareText(RemoveBackslashUnlessRoot(A), RemoveBackslashUnlessRoot(B)) = 0);
end;

procedure ReadRegistration;
var Key, Path: String;
begin
  Key := 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}_is1';
  if not RegQueryStringValue(HKLM64,Key,'InstallLocation',Path) then Exit;
  if (Length(Path) < 4) or (Copy(Path,2,2) <> ':\') or (Pos('"',Path) <> 0) then Exit;
  PreviousFolder := RemoveBackslashUnlessRoot(Path);
  RegQueryStringValue(HKLM64,Key,'DisplayVersion',RegisteredVersion);
end;

function SafeTarget(Exe, Folder: String): Boolean;
var Code: Integer;
begin
  Result := False;
  if Pos('"', Folder) <> 0 then Exit;
  if Exec(Exe, '--check-install "' + RemoveBackslashUnlessRoot(Folder) + '"',
     ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code) then Result := Code = 0;
  Log(Format('ZapretUI directory check [%s], result %d', [Folder,Code]));
end;

function ServiceCommand(Exe, Args: String): Boolean;
var Code: Integer;
begin
  Result := False;
  if CompareText(GetSHA256OfFile(Exe),'{#GetSHA256OfFile(PublishRoot + "\ZapretUI.Service.exe")}') <> 0 then Exit;
  if Exec(Exe, Args, ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code) then
    Result := Code = 0;
end;

procedure ExtractProbe;
begin
  if ProbeExtracted then Exit;
  // The single-file WPF build still uses native libraries beside the executable.
  ExtractTemporaryFile('D3DCompiler_47_cor3.dll');
  ExtractTemporaryFile('PenImc_cor3.dll');
  ExtractTemporaryFile('PresentationNative_cor3.dll');
  ExtractTemporaryFile('vcruntime140_cor3.dll');
  ExtractTemporaryFile('wpfgfx_cor3.dll');
  ExtractTemporaryFile('ZapretUI.exe');
  ProbeExtracted := True;
end;

function NewInstallFolder: String;
var Base, Candidate: String;
    I: Integer;
begin
  Result := '';
  Base := ExpandConstant('{autopf}\ZapretUI');
  for I := 0 to 20 do begin
    Candidate := Base;
    if I >= 1 then Candidate := Base + ' Network';
    if I >= 2 then Candidate := Candidate + ' ' + IntToStr(I);
    if not DirExists(Candidate) and not FileExists(Candidate) then begin
      Result := Candidate;
      Exit;
    end;
  end;
end;

procedure InitializeWizard;
var Probe: String;
begin
  ReadRegistration;
  ExtractProbe;
  Probe := ExpandConstant('{tmp}\ZapretUI.exe');
  // Never use /DIR supplied by an older updater as a service destination.
  if (PreviousFolder <> '') and
     FileExists(PreviousFolder + '\ZapretUI.exe') and
     SafeTarget(Probe, PreviousFolder) then
    ProtectedFolder := PreviousFolder
  else
    ProtectedFolder := NewInstallFolder;
  if ProtectedFolder <> '' then WizardForm.DirEdit.Text := ProtectedFolder;

  LauncherChoice := CreateInputOptionPage(wpSelectDir, 'Запуск ZapretUI',
    'Где разместить файл запуска ZapretUI.exe?',
    'Программа и служба останутся в защищённой папке. Файл запуска всегда открывает установленную версию.', True, False);
  LauncherChoice.Add('На рабочем столе');
  LauncherChoice.Add('В другой папке');
  LauncherChoice.Add('Не создавать файл запуска');
  LauncherChoice.SelectedValueIndex := StrToIntDef(GetPreviousData('LauncherChoice','0'),0);
  LauncherDir := CreateInputDirPage(LauncherChoice.ID, 'Папка для ZapretUI.exe',
    'Выберите папку, в которую у вас есть право записи.',
    'Здесь появится только файл запуска. Существующие файлы не заменяются.', False, '');
  LauncherDir.Add('Папка для запуска:');
  LauncherDir.Values[0] := GetPreviousData('LauncherFolder','');
  if (PreviousFolder <> '') and not SameFolder(PreviousFolder, ProtectedFolder) then begin
    // Keep the exact old launch location even on unattended /DIR upgrades.
    LauncherChoice.SelectedValueIndex := 1;
    LauncherDir.Values[0] := PreviousFolder;
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := ((PreviousFolder <> '') and not SameFolder(PreviousFolder, ProtectedFolder) and
             ((PageID = LauncherChoice.ID) or (PageID = LauncherDir.ID))) or
            ((PageID = LauncherDir.ID) and (LauncherChoice.SelectedValueIndex <> 1));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = LauncherDir.ID) and (Trim(LauncherDir.Values[0]) = '') then begin
    MsgBox('Выберите папку для файла запуска.', mbInformation, MB_OK);
    Result := False;
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'LauncherChoice', IntToStr(LauncherChoice.SelectedValueIndex));
  SetPreviousData(PreviousDataKey, 'LauncherFolder', LauncherDir.Values[0]);
end;

procedure PlaceLauncher;
var Destination, Action: String;
    Code: Integer;
begin
  if LauncherChoice.SelectedValueIndex = 2 then Exit;
  Destination := 'desktop';
  if LauncherChoice.SelectedValueIndex = 1 then
    Destination := RemoveBackslashUnlessRoot(Trim(LauncherDir.Values[0]));
  if (Destination = '') or (Pos('"', Destination) <> 0) then Exit;
  Action := '--place';
  if SameFolder(Destination,PreviousFolder) and not SameFolder(PreviousFolder,ProtectedFolder) then
    Action := '--migrate';
  // Trailing backslashes must be escaped before a closing command-line quote.
  if Copy(Destination,Length(Destination),1) = '\' then Destination := Destination + '\';
  if not ExecAsOriginalUser(ExpandConstant('{app}\ZapretUI.Launcher.exe'),
    Action + ' "' + Destination + '"', ExpandConstant('{app}'),SW_HIDE,ewWaitUntilTerminated,Code) or (Code <> 0) then begin
    Log('Launcher placement failed. Start menu entry remains available.');
    if not WizardSilent then
      MsgBox('ZapretUI установлен. Не удалось создать файл запуска. Проверьте права записи и наличие другого ZapretUI.exe. Открыть программу можно через меню «Пуск».', mbInformation, MB_OK);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not SameFolder(ProtectedFolder,ExpandConstant('{app}')) or
     not SafeTarget(ExpandConstant('{tmp}\ZapretUI.exe'), ExpandConstant('{app}')) then
  begin
    Result := 'Не удалось подобрать защищённую папку для службы ZapretUI. Проверьте права доступа к ' +
      ExpandConstant('{autopf}') + ' и повторите установку.';
    Exit;
  end;
  ExtractTemporaryFile('ZapretUI.Service.exe');
  if not ServiceCommand(ExpandConstant('{tmp}\ZapretUI.Service.exe'), '--prepare "' + ExpandConstant('{app}') + '"') then
    Result := 'Не удалось подготовить службу ZapretUI.Network. Проверьте путь предыдущей установки.';
end;

const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

procedure MigrateStartup;
var Scheduler, Root, Tasks, Task, Def: Variant;
    I: Integer;
    Name, Exe, Entry: String;
begin
  Exe := ExpandConstant('{app}\ZapretUI.exe');
  try
    Scheduler := CreateOleObject('Schedule.Service');
    Scheduler.Connect();
    Root := Scheduler.GetFolder('\');
    Tasks := Root.GetTasks(0);
    for I := Tasks.Count downto 1 do begin
      Task := Tasks.Item(I);
      Name := Task.Name;
      if (Name <> 'ZapretUI') and (Pos('ZapretUI.Login.',Name) <> 1) then Continue;
      Def := Task.Definition;
      if Def.Actions.Count <> 1 then Continue;
      if (CompareText(Def.Actions.Item(1).Path,Exe) <> 0) and
         ((PreviousFolder = '') or (CompareText(Def.Actions.Item(1).Path,PreviousFolder+'\ZapretUI.exe') <> 0)) then Continue;
      if Name = 'ZapretUI' then begin
        if Def.Actions.Item(1).Arguments = '' then Root.DeleteTask(Name,0);
      end else if Def.RegistrationInfo.Source = 'ZapretUI.8F4E2C91.Login' then begin
        if Task.Enabled then begin
          Entry := '"' + Exe + '" --tray';
          if not RegWriteStringValue(HKCU,RunKey,'ZapretUI',Entry) then RaiseException('Не удалось перенести автозапуск.');
        end;
        Root.DeleteTask(Name,0);
      end;
    end;
  except
    Log('Startup migration failed: ' + GetExceptionMessage);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Marker: String;
  Source: TArrayOfString;
begin
  if CurStep = ssInstall then
  begin
    if (PreviousFolder <> '') and not SameFolder(PreviousFolder,ExpandConstant('{app}')) then
      PreviousVersion := RegisteredVersion
    else if not GetVersionNumbersString(ExpandConstant('{app}\ZapretUI.exe'), PreviousVersion) then
      PreviousVersion := '';
  end;
  if CurStep = ssPostInstall then
  begin
    if not ServiceCommand(ExpandConstant('{app}\ZapretUI.Service.exe'), '--install') then
      RaiseException('Не удалось установить службу ZapretUI.Network.');
    MigrateStartup;
    PlaceLauncher;
    if (PreviousFolder <> '') and not SameFolder(PreviousFolder,ExpandConstant('{app}')) then begin
      SetArrayLength(Source,1);
      Source[0] := PreviousFolder;
      if not SaveStringsToUTF8File(ExpandConstant('{app}\previous-install.txt'),Source,False) then
        Log('Unable to save source directory for list migration');
    end;
    Marker := ExpandConstant('{app}\upgrade-from.txt');
    if not SaveStringToFile(Marker, '{#ReleaseVersion}|' + PreviousVersion, False) then
      Log('Unable to save previous version');
  end;
end;

function IsLegacyStartLink: Boolean;
var
  LinkPath: String;
  Shell, Shortcut: Variant;
begin
  Result := False;
  LinkPath := ExpandConstant('{autoprograms}\Zapret UI.lnk');
  if not FileExists(LinkPath) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(LinkPath);
    Result := (CompareText(ExtractFileName(Shortcut.TargetPath), 'schtasks.exe') = 0)
      and (CompareText(Shortcut.Arguments, '/run /tn "ZapretUI"') = 0)
      and (SameFolder(Shortcut.WorkingDirectory,ExpandConstant('{app}')) or SameFolder(Shortcut.WorkingDirectory,PreviousFolder));
  except
    Log('Could not verify legacy Start shortcut: ' + GetExceptionMessage);
  end;
end;

function RestartAfterUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:ZAPRETUPDATE|0}') = '1');
end;

function CanRunCleanup: Boolean;
begin
  Result :=
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\ZapretUI.exe')),'{#GetSHA256OfFile(PublishRoot + "\ZapretUI.exe")}') = 0) and
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\D3DCompiler_47_cor3.dll')),'{#GetSHA256OfFile(PublishRoot + "\D3DCompiler_47_cor3.dll")}') = 0) and
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\PenImc_cor3.dll')),'{#GetSHA256OfFile(PublishRoot + "\PenImc_cor3.dll")}') = 0) and
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\PresentationNative_cor3.dll')),'{#GetSHA256OfFile(PublishRoot + "\PresentationNative_cor3.dll")}') = 0) and
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\vcruntime140_cor3.dll')),'{#GetSHA256OfFile(PublishRoot + "\vcruntime140_cor3.dll")}') = 0) and
    (CompareText(GetSHA256OfFile(ExpandConstant('{app}\wpfgfx_cor3.dll')),'{#GetSHA256OfFile(PublishRoot + "\wpfgfx_cor3.dll")}') = 0);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Scheduler, Root, Tasks, Task, Def: Variant;
  I, ExitCode: Integer;
  TaskName, ExePath, Entry: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  ExePath := ExpandConstant('{app}\ZapretUI.exe');
  if RegQueryStringValue(HKCU,RunKey,'ZapretUI',Entry) then
    if CompareText(Entry,'"' + ExePath + '" --tray') = 0 then RegDeleteValue(HKCU,RunKey,'ZapretUI');
  try
    if not ServiceCommand(ExpandConstant('{app}\ZapretUI.Service.exe'),'--remove') then Log('Service removal failed');
  except
    Log('Service verification failed');
  end;
  try
    if FileExists(ExePath) and CanRunCleanup then
    begin
      if not Exec(ExePath,'--uninstall-network',ExpandConstant('{sys}'),SW_HIDE,ewWaitUntilTerminated,ExitCode) or (ExitCode <> 0) then
        Log('Network settings could not be fully restored');
    end else Log('Skipping network cleanup: unverified executable');
  except
    Log('Network cleanup failed: ' + GetExceptionMessage);
  end;
  try
    Scheduler := CreateOleObject('Schedule.Service');
    Scheduler.Connect();
    Root := Scheduler.GetFolder('\');
    Tasks := Root.GetTasks(0);
    for I := Tasks.Count downto 1 do begin
      Task := Tasks.Item(I);
      TaskName := Task.Name;
      if (Pos('ZapretUI.Login.', TaskName) = 1) or (TaskName = 'ZapretUI') then begin
        Def := Task.Definition;
        if (Def.Actions.Count = 1) then
          if CompareText(Def.Actions.Item(1).Path, ExePath) = 0 then begin
            if TaskName = 'ZapretUI' then
              Root.DeleteTask(TaskName, 0)
            else if Def.RegistrationInfo.Source = 'ZapretUI.8F4E2C91.Login' then
              Root.DeleteTask(TaskName, 0);
          end;
      end;
    end;
  except
    Log('Could not remove ZapretUI tasks: ' + GetExceptionMessage);
  end;
end;


