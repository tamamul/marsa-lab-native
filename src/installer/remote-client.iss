#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{C7A2D3B5-6E8F-4D1A-8B20-7E3F9A5C6D03}
AppName=MARSA Lab Remote Client
AppVersion={#AppVersion}
AppPublisher=SMK Ma'arif 9 Kebumen
DefaultDirName={autopf}\MarsaLab\RemoteClient
DisableProgramGroupPage=yes
DisableDirPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir=..\out
OutputBaseFilename=MarsaLab-RemoteClient-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Dirs]
Name: "{commonappdata}\MarsaLab\RemoteClient"; Permissions: users-modify

[Files]
Source: "..\..\dist\remote-client\*"; DestDir: "{app}"; Excludes: "appsettings.json"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MarsaLabRemoteClient"; ValueData: """{app}\MarsaLab.RemoteClient.exe"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\MarsaLab.RemoteClient.exe"; Flags: nowait postinstall skipifsilent runasoriginaluser; Description: "Jalankan MARSA Lab Remote Client sekarang"

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im MarsaLab.RemoteClient.exe"; Flags: runhidden

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  ServerPage: TInputQueryWizardPage;

function IsAlnum(const S: String): Boolean;
var i: Integer; c: Char;
begin
  Result := True;
  for i := 1 to Length(S) do
  begin
    c := S[i];
    if not (((c >= '0') and (c <= '9')) or ((c >= 'A') and (c <= 'Z')) or ((c >= 'a') and (c <= 'z'))) then
    begin Result := False; Exit; end;
  end;
end;

function ConfigPath: String;
begin
  Result := ExpandConstant('{app}\appsettings.json');
end;

procedure InitializeWizard;
begin
  ServerPage := CreateInputQueryPage(wpWelcome, 'Koneksi ke server', 'Alamat Gateway MARSA Lab',
  'Gunakan URL Gateway publik /c/{LabId}. Masukkan Token Client dari konfigurasi Gateway mandiri (bukan token Guru).');
  ServerPage.Add('Alamat Gateway:', False);
  ServerPage.Add('Token client:', False);
  ServerPage.Values[0] := ExpandConstant('{param:SERVER|}');
  ServerPage.Values[1] := ExpandConstant('{param:TOKEN|}');
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  u, labId: String;
  p, schemeEnd: Integer;
begin
  Result := True;

  if CurPageID = ServerPage.ID then
  begin
    u := Lowercase(Trim(ServerPage.Values[0]));
    p := Pos('/c/', u);
    schemeEnd := Pos('://', u);

    if not ((Pos('http://', u) = 1) or (Pos('https://', u) = 1)) or
       (schemeEnd = 0) or (p <= schemeEnd + 3) or
       (Pos('"', u) > 0) or (Pos('\', u) > 0) or
       (Pos(' ', u) > 0) or (Pos(#13, u) > 0) or
       (Pos(#10, u) > 0) or (Pos('?', u) > 0) or
       (Pos('#', u) > 0) then
    begin
      MsgBox('URL harus berbentuk https://domain/c/NAMA_LAB.', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    labId := Copy(u, p + 3, Length(u));
    while (Length(labId) > 0) and (labId[Length(labId)] = '/') do
      Delete(labId, Length(labId), 1);

    if (labId = '') or (Pos('/', labId) > 0) then
    begin
      MsgBox('Isi LabId pada URL, contoh: https://relay.marsa9.com/c/lab4', mbError, MB_OK);
      Result := False;
    end
    else if (Length(ServerPage.Values[1]) < 24) or
            not IsAlnum(ServerPage.Values[1]) then
    begin
      MsgBox('Token minimal 24 karakter, hanya huruf dan angka.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var rc: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im MarsaLab.RemoteClient.exe', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SaveStringToFile(ConfigPath,
      '{"ServerUrl":"' + ServerPage.Values[0] + '","Token":"' + ServerPage.Values[1] + '","ClientId":"","HeartbeatSeconds":5}',
      False);
end;
