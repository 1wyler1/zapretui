[Setup]
AppId={{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}
AppName=ZapretUI
#ifndef ReleaseVersion
#define ReleaseVersion "1.1.3"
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
; The service always uses its own engine. The desktop app can be deployed elsewhere.
Source: "{#PublishRoot}\ZapretUI.Service.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\ZapretUI.Launcher.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\core\v{#ReleaseVersion}\bin\WinDivert64.sys"; DestDir: "{app}\core\v{#ReleaseVersion}\bin"; Flags: ignoreversion uninsrestartdelete
Source: "{#PublishRoot}\core\*"; Excludes: "*-user.txt,*.backup,*.pdb,WinDivert64.sys"; DestDir: "{app}\core"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishRoot}\*"; Excludes: "\core\*,ZapretUI.Service.exe,ZapretUI.Launcher.exe,*-user.txt,*.backup,*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs; Check: not ExternalClient
Source: "{#PublishRoot}\*"; Excludes: "ZapretUI.Service.exe,ZapretUI.Launcher.exe,*-user.txt,*.backup,*.pdb"; DestDir: "{app}\.client"; Flags: ignoreversion recursesubdirs deleteafterinstall; Check: ExternalClient
Source: "{#PublishRoot}\ZapretUI.Launcher.exe"; DestDir: "{app}"; DestName: "ZapretUI.exe"; Flags: ignoreversion; Check: ExternalClient
Source: "ZapretUI\Assets\app.ico"; DestDir: "{app}"; DestName: "ZapretUI-Sunset-v3.ico"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{autoprograms}\Zapret UI.lnk"; Check: IsLegacyStartLink

[Icons]
; Stage the link with the client so it is installed and removed with the user's permissions.
Name: "{app}\.client\Uninstall ZapretUI"; Filename: "{uninstallexe}"; WorkingDir: "{app}"; Check: ExternalClient
Name: "{autoprograms}\ZapretUI"; Filename: "{app}\ZapretUI.exe"; IconFilename: "{app}\ZapretUI-Sunset-v3.ico"; AppUserModelID: "1wyler1.ZapretUI"; WorkingDir: "{app}"
Name: "{group}\Удалить Zapret UI"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\ZapretUI.Launcher.exe"; WorkingDir: "{app}"; Description: "Запустить Zapret UI"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
Type: files; Name: "{app}\client-core-history.txt"
Type: files; Name: "{app}\client-location.txt"
Type: files; Name: "{app}\client-files.txt"
Type: dirifempty; Name: "{app}\.client"
Type: files; Name: "{app}\upgrade-from.txt"
Type: files; Name: "{app}\previous-install.txt"

[Code]
var
  PreviousVersion, PreviousFolder, RegisteredVersion: String;
  ProbeExtracted: Boolean;
  ProtectedFolder: String;
  ClientDir: TInputDirWizardPage;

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

function ServiceResult(Exe, Args: String): Integer;
var Code: Integer;
begin
  Result := -1;
  try
    if CompareText(GetSHA256OfFile(Exe),'{#GetSHA256OfFile(PublishRoot + "\ZapretUI.Service.exe")}') <> 0 then Exit;
    if Exec(Exe, Args, ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code) then
      Result := Code;
  except
    Log('Helper error: ' + GetExceptionMessage);
  end;
end;

function ServiceCommand(Exe, Args: String): Boolean;
begin
  Result := ServiceResult(Exe, Args) = 0;
end;

function DnsRecoveryMessage(Code: Integer): String;
begin
  case Code of
    5: Result := 'Служба ZapretUI.Network снова запущена.';
    6: Result := 'Не удалось повторно запустить службу ZapretUI.Network.';
    7: Result := 'Служба ZapretUI.Network была остановлена до проверки DNS.';
  else
    Result := '';
    Exit;
  end;
  Result := 'Не удалось подтвердить восстановление DNS. ' + Result + #13#10 +
    'Подключите прежний сетевой адаптер и повторите попытку. ' +
    'Если потребуется, верните исходные настройки DNS IPv4 этого адаптера в Windows вручную.';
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

function ClientFolder: String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(ClientDir.Values[0]));
end;

function ExternalClient: Boolean;
begin
  Result := not SameFolder(ClientFolder, ProtectedFolder);
end;

// 1.0.55 kept the user's launcher separate from the registered service.
// Inspect metadata only. Never execute anything from this directory as admin.
function SavedClient: String;
var Choice, Candidate, Helper: String;
    Code: Integer;
begin
  Result := GetPreviousData('ClientFolder','');
  if (PreviousFolder = '') or not SameFolder(PreviousFolder,ProtectedFolder) then begin
    if Result = '' then Result := PreviousFolder;
    Exit;
  end;
  if (Result <> '') and not SameFolder(Result, ProtectedFolder) then Exit;
  Choice := GetPreviousData('LauncherChoice','');
  if Choice = '1' then Candidate := Trim(GetPreviousData('LauncherFolder',''))
  else if (Choice = '0') or ((Choice = '') and (RegisteredVersion = '1.0.55')) then
    Candidate := ExpandConstant('{userdesktop}')
  else Exit;
  Candidate := RemoveBackslashUnlessRoot(Candidate);
  if (Length(Candidate)<4) or (Copy(Candidate,2,2)<>':\') or (Pos('"',Candidate)<>0)
      or SameFolder(Candidate,ProtectedFolder) then Exit;
  Helper := ExpandConstant('{tmp}\ZapretUI.Service.exe');
  if Exec(Helper,'--legacy-launcher "' + Candidate + '"',ExpandConstant('{sys}'),
          SW_HIDE,ewWaitUntilTerminated,Code) and (Code = 0) then begin
    // Keep the old desktop launcher pointing to the registered app.
    // Never scatter the DLLs and engine across the desktop itself.
    if SameFolder(Candidate,ExpandConstant('{userdesktop}')) then
      Result := AddBackslash(Candidate) + 'ZapretUI'
    else
      Result := Candidate;
    Log('ZapretUI legacy launcher detected');
  end;
end;

procedure InitializeWizard;
var Probe, Selected, Requested: String;
begin
  ReadRegistration;
  Requested := RemoveBackslashUnlessRoot(WizardForm.DirEdit.Text);
  ExtractProbe;
  ExtractTemporaryFile('ZapretUI.Service.exe');
  Probe := ExpandConstant('{tmp}\ZapretUI.exe');
  if (PreviousFolder <> '') and FileExists(PreviousFolder + '\ZapretUI.exe') and
     SafeTarget(Probe, PreviousFolder) then
    ProtectedFolder := PreviousFolder
  else
    ProtectedFolder := NewInstallFolder;
  Selected := SavedClient;
  if (Selected = '') then Selected := ProtectedFolder;
  // Legacy updaters supply /DIR for the protected host, even for external installs.
  if not SameFolder(Requested,ExpandConstant('{autopf}\ZapretUI')) and
     not ((ExpandConstant('{param:ZAPRETUPDATE|0}') = '1') and
          SameFolder(Requested,PreviousFolder)) then Selected := Requested;
  // /DIR from an earlier updater is a client choice, never the service location.
  if ProtectedFolder <> '' then WizardForm.DirEdit.Text := ProtectedFolder;
  ClientDir := CreateInputDirPage(wpSelectDir, 'Папка установки ZapretUI',
    'Куда установить приложение?',
    'Здесь будут ZapretUI.exe, библиотеки и папка core. Можно выбрать рабочий стол или другой диск. Служба Windows устанавливается отдельно.',
    True, 'ZapretUI');
  ClientDir.Add('Папка приложения:');
  ClientDir.Values[0] := Selected;
end;

function ClientPathValid: Boolean;
var Value: String;
begin
  Value := ClientFolder;
  Result := (Length(Value) > 3) and (Copy(Value,2,2) = ':\') and
    (Pos('"',Value) = 0) and (Pos('..\',Value) = 0) and
    (Pos(':',Copy(Value,3,Length(Value))) = 0) and
    (Pos('/',Value) = 0) and (Pos('*',Value) = 0) and (Pos('?',Value) = 0);
  if Result and ExternalClient then
    Result := (Pos(Lowercase(AddBackslash(ProtectedFolder)),Lowercase(AddBackslash(Value))) <> 1) and
      (Pos(Lowercase(AddBackslash(Value)),Lowercase(AddBackslash(ProtectedFolder))) <> 1);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = ClientDir.ID) and not ClientPathValid then begin
    MsgBox('Выберите отдельную папку на локальном диске, например D:\ZapretUI.',mbInformation,MB_OK);
    Result := False;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := 'Папка приложения' + NewLine + Space + ClientFolder;
  if MemoGroupInfo <> '' then Result := Result + NewLine + NewLine + MemoGroupInfo;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey,'ClientFolder',ClientFolder);
end;

function DeployClient: Boolean;
var Code: Integer;
    Lines: TArrayOfString;
    Home, Helper: String;
begin
  Result := False;
  Home := ExpandConstant('{app}');
  Helper := Home + '\ZapretUI.Service.exe';
  if ExternalClient then begin
    try
      if not FileExists(Home+'\.client\Uninstall ZapretUI.lnk') then Exit;
      if not FileCopy(Home+'\upgrade-from.txt',Home+'\.client\upgrade-from.txt',False) then Exit;
      if FileExists(Home+'\previous-install.txt') then
        if not FileCopy(Home+'\previous-install.txt',Home+'\.client\previous-install.txt',False) then Exit;
      if not ServiceCommand(Helper,'--inventory "' + ClientFolder + '"') then Exit;
      if not ExecAsOriginalUser(Helper,'--deploy-client "' + ClientFolder + '"',
         Home, SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then begin
        Log(Format('ZapretUI client deployment failed (%d)',[Code]));
        Exit;
      end;
      // Publish the new inventory only after client verification and rollback handling.
      if not FileCopy(Home+'\.client\client-core-history.txt',Home+'\client-core-history.txt',False) then Exit;
      if not FileCopy(Home+'\.client\client-files.txt',Home+'\client-files.txt',False) then Exit;
    finally
      DeleteFile(Home+'\.client\client-files.txt');
      DeleteFile(Home+'\.client\client-core-history.txt');
      DeleteFile(Home+'\.client\Uninstall ZapretUI.lnk');
      DeleteFile(Home+'\.client\upgrade-from.txt');
      DeleteFile(Home+'\.client\previous-install.txt');
    end;
    SetArrayLength(Lines,1);
    Lines[0] := ClientFolder;
    if not SaveStringsToUTF8File(Home+'\client-location.txt',Lines,False) then Exit;
  end else begin
    if FileExists(Home+'\client-location.txt') and not DeleteFile(Home+'\client-location.txt') then Exit;
  end;
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Code: Integer;
begin
  Result := '';
  if not ClientPathValid then begin
    Result := 'Выберите отдельную папку приложения на локальном диске.';
    Exit;
  end;
  if not SameFolder(ProtectedFolder,ExpandConstant('{app}')) or
     not SafeTarget(ExpandConstant('{tmp}\ZapretUI.exe'), ExpandConstant('{app}')) then
  begin
    Result := 'Не удалось подобрать защищённую папку для службы ZapretUI. Проверьте права доступа к ' +
      ExpandConstant('{autopf}') + ' и повторите установку.';
    Exit;
  end;
  if ExternalClient then begin
    if not ExecAsOriginalUser(ExpandConstant('{tmp}\ZapretUI.Service.exe'),'--probe-client "' + ClientFolder + '"',
       ExpandConstant('{sys}'),SW_HIDE,ewWaitUntilTerminated,Code) or (Code <> 0) then begin
      Result := 'Не удалось записать файлы в выбранную папку или в ней уже есть другой ZapretUI.exe. Выберите отдельную папку с правом записи.';
      Exit;
    end;
  end;
  Code := ServiceResult(ExpandConstant('{tmp}\ZapretUI.Service.exe'), '--prepare "' + ExpandConstant('{app}') + '"');
  if Code = 0 then Exit;
  Log(Format('ZapretUI prepare result %d', [Code]));
  Result := DnsRecoveryMessage(Code);
  if Result = '' then
    Result := 'Не удалось подготовить службу ZapretUI.Network. Проверьте путь предыдущей установки.';
end;

const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

procedure MigrateStartup;
var Scheduler, Root, Tasks, Task, Def: Variant;
    I: Integer;
    Name, Exe, Entry: String;
begin
  Exe := ClientFolder+'\ZapretUI.exe';
  if RegQueryStringValue(HKCU,RunKey,'ZapretUI',Entry) and (PreviousFolder <> '') and
    (CompareText(Entry,'"'+PreviousFolder+'\ZapretUI.exe" --tray') = 0) then
    RegWriteStringValue(HKCU,RunKey,'ZapretUI','"'+Exe+'" --tray');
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
  Marker, Reason: String;
  LaunchCode, ServiceCode: Integer;
  Source: TArrayOfString;
begin
  if CurStep = ssInstall then
  begin
    if RegisteredVersion <> '' then
      PreviousVersion := RegisteredVersion
    else if not GetVersionNumbersString(ExpandConstant('{app}\ZapretUI.exe'), PreviousVersion) then
      PreviousVersion := '';
  end;
  if CurStep = ssPostInstall then
  begin
    if (PreviousFolder <> '') and not SameFolder(PreviousFolder,ExpandConstant('{app}')) then begin
      SetArrayLength(Source,1);
      Source[0] := PreviousFolder;
      if not SaveStringsToUTF8File(ExpandConstant('{app}\previous-install.txt'),Source,False) then
        Log('Unable to save source directory for list migration');
    end;
    Marker := ExpandConstant('{app}\upgrade-from.txt');
    if not SaveStringToFile(Marker, '{#ReleaseVersion}|' + PreviousVersion, False) then
      Log('Unable to save previous version');
    if not DeployClient then
      RaiseException('Не удалось записать файлы ZapretUI. Проверьте права записи, закройте приложение и выберите отдельную папку.');
    ServiceCode := ServiceResult(ExpandConstant('{app}\ZapretUI.Service.exe'), '--install');
    if ServiceCode <> 0 then begin
      Log(Format('ZapretUI install result %d', [ServiceCode]));
      Reason := DnsRecoveryMessage(ServiceCode);
      if Reason = '' then Reason := 'Не удалось установить службу ZapretUI.Network.';
      RaiseException(Reason);
    end;
    MigrateStartup;
    // A normal [Run] entry runs before the external client is deployed.
    Log('ZapretUI client deployed and service installed');
    if WizardSilent and (ExpandConstant('{param:ZAPRETUPDATE|0}') = '1') then begin
      Log('Starting updated ZapretUI as original user');
      if not ExecAsOriginalUser(ExpandConstant('{app}\ZapretUI.Launcher.exe'), '',
         ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, LaunchCode) then
        Log(Format('ZapretUI launch failed (%d)', [LaunchCode]));
    end;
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

procedure RemoveComponents;
var Code: Integer;
    Reason: String;
begin
  Code := ServiceResult(ExpandConstant('{app}\ZapretUI.Service.exe'),'--remove');
  Log(Format('ZapretUI cleanup result %d',[Code]));
  if Code = 0 then Exit;
  case Code of
    -1,12: Reason := 'Не удалось проверить файлы установки. Установите ZapretUI поверх этой версии и повторите удаление.';
    2: Reason := 'Служба принадлежит другой установке ZapretUI. Проверьте, из какой папки запущено удаление.';
    3,4: Reason := 'Компоненты ZapretUI ещё работают. Закройте приложение во всех сеансах Windows и повторите удаление.';
    5,6,7: Reason := DnsRecoveryMessage(Code);
    10: Reason := 'Файлы ZapretUI заняты. Закройте использующие их программы и повторите удаление.';
    11: Reason := 'Нет доступа к файлам приложения. Проверьте права на папку и атрибут «Только чтение».';
    13: Reason := 'Не удалось перейти к обычным правам пользователя. Запустите удаление из своей учётной записи Windows.';
    14: Reason := 'Не удалось очистить папку приложения. Проверьте доступность диска и повторите удаление.';
  else
    Reason := 'Не удалось завершить удаление ZapretUI. Повторите попытку после перезагрузки Windows.';
  end;
  SuppressibleMsgBox(Reason + #13#10 + Format('Код удаления %d',[Code]), mbError, MB_OK, IDOK);
  Abort;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Scheduler, Root, Tasks, Task, Def: Variant;
  I, ExitCode: Integer;
  TaskName, ExePath, Entry: String;
  Lines: TArrayOfString;
begin
  if CurUninstallStep = usAppMutexCheck then begin
    // After confirmation, request a normal exit even when the only window is hidden.
    // Inno's AppMutex check still protects unsaved work if the user cancels closing.
    if not ServiceCommand(ExpandConstant('{app}\ZapretUI.Service.exe'),'--close-client') then
      Log('Shutdown not confirmed, checking AppMutex');
    Exit;
  end;
  if CurUninstallStep <> usUninstall then Exit;
  RemoveComponents;
  ExePath := ExpandConstant('{app}\ZapretUI.exe');
  if RegQueryStringValue(HKCU,RunKey,'ZapretUI',Entry) then begin
    if CompareText(Entry,'"'+ExePath+'" --tray') = 0 then RegDeleteValue(HKCU,RunKey,'ZapretUI');
    if FileExists(ExpandConstant('{app}\client-location.txt')) and
      LoadStringsFromFile(ExpandConstant('{app}\client-location.txt'),Lines) and (GetArrayLength(Lines) = 1) then
        if CompareText(Entry,'"'+Lines[0]+'\ZapretUI.exe" --tray') = 0 then RegDeleteValue(HKCU,RunKey,'ZapretUI');
  end;
  if not FileExists(ExpandConstant('{app}\client-location.txt')) then try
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


