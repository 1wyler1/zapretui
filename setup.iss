[Setup]
AppId={{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}
AppName=ZapretUI
#ifndef ReleaseVersion
#define ReleaseVersion "1.0.45"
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
DisableDirPage=no
UsePreviousAppDir=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительно:"

#ifndef PublishRoot
#define PublishRoot "publish"
#endif
[Files]
Source: "{#PublishRoot}\*"; Excludes: "*-user.txt,*.backup,*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

Source: "ZapretUI\Assets\app.ico"; DestDir: "{app}"; DestName: "ZapretUI-Sunset-v3.ico"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{autoprograms}\Zapret UI.lnk"; Check: IsLegacyStartLink

[Icons]
Name: "{autoprograms}\ZapretUI"; Filename: "{sys}\schtasks.exe"; Parameters: "/run /tn ""ZapretUI"""; IconFilename: "{app}\ZapretUI-Sunset-v3.ico"; AppUserModelID: "1wyler1.ZapretUI"; WorkingDir: "{app}"; Flags: runminimized
Name: "{autodesktop}\Zapret UI"; Filename: "{sys}\schtasks.exe"; Parameters: "/run /tn ""ZapretUI"""; IconFilename: "{app}\ZapretUI-Sunset-v3.ico"; AppUserModelID: "1wyler1.ZapretUI"; WorkingDir: "{app}"; Tasks: desktopicon; Flags: runminimized
Name: "{group}\Удалить Zapret UI"; Filename: "{uninstallexe}"

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""$u = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name; $a = New-ScheduledTaskAction -Execute '{code:PSAppPath}\ZapretUI.exe' -WorkingDirectory '{code:PSAppPath}'; $p = New-ScheduledTaskPrincipal -UserId $u -LogonType Interactive -RunLevel Highest; $s = New-ScheduledTaskSettingsSet -MultipleInstances Parallel -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero); Register-ScheduledTask -TaskName 'ZapretUI' -Action $a -Principal $p -Settings $s -Force"""; Flags: runhidden waituntilterminated
Filename: "{app}\ZapretUI.exe"; WorkingDir: "{app}"; Description: "Запустить Zapret UI"; Flags: nowait postinstall skipifsilent runascurrentuser

Filename: "{app}\ZapretUI.exe"; WorkingDir: "{app}"; Flags: nowait runascurrentuser; Check: RestartAfterUpdate

[UninstallDelete]
Type: files; Name: "{app}\upgrade-from.txt"

[Code]
var
  PreviousVersion: String;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Marker: String;
begin
  if CurStep = ssInstall then
  begin
    if not GetVersionNumbersString(ExpandConstant('{app}\ZapretUI.exe'), PreviousVersion) then
      PreviousVersion := '';
  end;
  if CurStep = ssPostInstall then
  begin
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
      and (CompareText(Shortcut.WorkingDirectory, ExpandConstant('{app}')) = 0);
  except
    Log('Could not verify legacy Start shortcut: ' + GetExceptionMessage);
  end;
end;

function RestartAfterUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:ZAPRETUPDATE|0}') = '1');
end;

function PSAppPath(Param: String): String;
begin
  Result := ExpandConstant('{app}');
  StringChangeEx(Result, #39, #39#39, True);
end;
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Scheduler, Root, Tasks, Task, Def: Variant;
  I: Integer;
  TaskName, ExePath: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  ExePath := ExpandConstant('{app}\ZapretUI.exe');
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


