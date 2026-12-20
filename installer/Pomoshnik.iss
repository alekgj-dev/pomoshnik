; Помошник (Pomoshnik) – Inno Setup 6 script.
; Build with installer\build.ps1 (it passes AppVersion, AppDir and OutputName).
; This file must stay UTF-8 with BOM (Cyrillic text).
;
; Flow: welcome -> ElevenLabs API key -> helper/city -> NVDA task -> install files -> install-deps.ps1 (visible console)
;       -> Pomoshnik.exe --set-elevenlabs-key <key> (hidden) -> --set-profile (hidden) -> finish page.
; The "nvdamk" task (checked by default) passes -SetNvdaMacedonian to install-deps.ps1.
; Contract: see ..\ARCHITECTURE.md ("Installed layout", "Pomoshnik.exe command line").

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppDir
  #define AppDir "..\dist\app"
#endif
#ifndef OutputName
  #define OutputName "PomoshnikSetup"
#endif
#define AppExe "Pomoshnik.exe"

[Setup]
AppId={{6F1D3C52-8B0E-4D7A-9C41-2E5B7A90D3F4}
AppName=Помошник
AppVersion={#AppVersion}
AppVerName=Помошник {#AppVersion}
AppPublisher=Помошник
VersionInfoProductName=Pomoshnik
VersionInfoDescription=Pomoshnik Setup
DefaultDirName={localappdata}\Programs\Pomoshnik
DefaultGroupName=Помошник
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableWelcomePage=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
ShowLanguageDialog=no
WizardStyle=modern
OutputDir=..\dist
OutputBaseFilename={#OutputName}
SetupIconFile=..\src\Pomoshnik\pomoshnik.ico
Compression=lzma2/max
SolidCompression=yes
UninstallDisplayName=Помошник
UninstallDisplayIcon={app}\{#AppExe}
; We stop a running Pomoshnik ourselves (taskkill in PrepareToInstall), no prompts.
CloseApplications=no
RestartApplications=no
SetupLogging=yes
UsedUserAreasWarning=no

[Languages]
Name: "mk"; MessagesFile: "Macedonian.isl"

[Messages]
mk.WelcomeLabel1=Добредојдовте во инсталацијата на Помошник
mk.WelcomeLabel2=Помошник е гласовен помошник: се држи десниот Ctrl, се зборува на македонски, а Помошник го управува компјутерот и одговара преку NVDA.%n%nИнсталацијата ќе ги провери и, ако недостасуваат, ќе ги инсталира потребните програми: Node.js, uv, Brave, Claude Code и NVDA, и македонски глас за Windows. Потребна е интернет врска. Може да трае од неколку минути до половина час.%n%nПодгответе: неговата Claude сметка (Pro или повисока) и API клуч од неговата ElevenLabs сметка.%n%nАко Windows праша за дозвола, кликнете „Да“.
mk.FinishedHeadingLabel=Помошник е инсталиран
mk.FinishedLabel=Помошник е инсталиран и ќе се стартува сам секогаш кога ќе се вклучи компјутерот.%n%n1. Прелистувач за најава: најавете се на Gmail, Facebook и YouTube со неговите сметки. Прозорецот може да остане отворен.%n2. Врски на Claude: на страницата што ќе се отвори (claude.ai › Settings › Connectors), најавени со НЕГОВАТА сметка на Claude, поврзете ги Gmail, Google Calendar и Google Drive со неговата Google сметка. Без ова Помошник не може да ги чита мејловите без прелистувач.%n%nКористење: држете го десниот Ctrl и зборувајте. Контакти и податоци се уредуваат преку Старт мени → «Помошник – контакти» / «Помошник – податоци за него».
mk.FinishedLabelNoIcons=Помошник е инсталиран.
mk.SelectTasksLabel2=Помошник ги изговара одговорите преку NVDA. Ако гласот на NVDA не е македонски, одговорите ќе звучат неразбирливо.%n%nИнсталацијата ги менува само деловите на NVDA што уште не се на македонски (јазик на менијата и глас) и прво прави резервна копија од поставките на NVDA. Ако NVDA е вклучен, ќе се исклучи и повторно вклучи за неколку секунди.

[CustomMessages]
mk.KeyPageCaption=ElevenLabs клуч
mk.KeyPageDescription=Клуч за препознавање на говорот
mk.KeyPageText=Помошник користи ElevenLabs за да го претвори говорот во текст. Потребен е API клуч од неговата ElevenLabs сметка.%n%nКаде се наоѓа клучот:%n1. Отворете elevenlabs.io и најавете се.%n2. Отворете „Developers“ → „API Keys“.%n3. Кликнете „Create API Key“. Ако има ограничувања, дозволете „Speech to Text“ и „User → Read“.%n4. Копирајте го клучот и залепете го подолу (Ctrl+V).
mk.KeyPageAlreadySaved=%n%nКлуч веќе е зачуван. Оставете го полето празно за да го задржите стариот клуч.
mk.KeyPagePrompt=API &клуч:
mk.HelperPageCaption=Кој да се повика за помош
mk.HelperPageDescription=Помошникот ќе го каже ова кога нешто нема да работи
mk.HelperPageText=Кога нешто нема да работи (на пример треба повторна најава), Помошникот ќе му каже на кого да се јави, на пример: «Јавете се на Петар, на 070 123 456, за да се поправи.»%n%nВнесете го името и телефонот на човекот што ќе му помага (најчесто вие). Градот се користи за временската прогноза.%n%nПразно поле = не се менува. Сè ова може да се смени и подоцна: Старт мени → «Помошник – податоци за него».
mk.HelperNamePrompt=&Име на помошникот (како ќе го изговори Помошникот):
mk.HelperPhonePrompt=&Телефон на помошникот:
mk.HelperCityPrompt=&Неговиот град:
mk.KeyEmptyConfirm=Не внесовте ElevenLabs клуч. Без него Помошник не може да го слуша говорот.%n%nДали сепак сакате да продолжите без клуч? (Подоцна можете повторно да ја стартувате инсталацијата и да го внесете.)
mk.StatusDeps=Ги проверувам и инсталирам потребните програми (во посебниот прозорец)…
mk.StatusKey=Го проверувам ElevenLabs клучот…
mk.DepsFailedTitle=Не се инсталираше сè што е потребно
mk.DepsFailed=Некои потребни програми не можеа да се инсталираат (подробности има во црниот прозорец и во дневникот %1).%n%nПроверете ја интернет врската. Ако Windows прашува за дозвола, кликнете „Да“.%n%nДа се обидам повторно?
mk.DepsLoginFailed=Сите програми се инсталирани, но најавата во Claude не е завршена. Без неа Помошник не може да работи.%n%nДа се обидам повторно? (Ќе се отвори прелистувач – најавете се со НЕГОВАТА Claude сметка.)
mk.BtnRetry=&Обиди се повторно
mk.BtnContinue=&Продолжи без тоа
mk.KeyRejectedTitle=ElevenLabs клучот не е прифатен
mk.KeyRejected=ElevenLabs не го прифати клучот. Проверете дали е копиран целиот клуч (без празни места) и дали клучот има дозвола „Speech to Text“ и „User → Read“.%n%nВнесете го клучот повторно:
mk.KeyNetworkTitle=Нема врска со ElevenLabs
mk.KeyNetwork=Клучот не можеше да се провери затоа што нема врска со ElevenLabs. Проверете дали компјутерот е поврзан на интернет.%n%nДа се обидам повторно?
mk.KeyNetworkSkipped=Клучот НЕ е зачуван. Кога ќе има интернет, стартувајте ја инсталацијата повторно и внесете го клучот.
mk.KeyUnknownError=Клучот не можеше да се зачува (код на грешка %1).%n%nСтартувајте ја инсталацијата повторно. Ако проблемот остане, испратете ги датотеките од %2 на тој што ви помага.
mk.KeySkipped=Клучот НЕ е зачуван. Помошник нема да може да го слуша говорот додека не се внесе клуч (стартувајте ја инсталацијата повторно).
mk.KeyDialogCaption=ElevenLabs клуч
mk.BtnOk=Прифати
mk.BtnCancel=Откажи
mk.RunBrowser=Отвори прелистувач за најава на сајтови (Gmail, Facebook, YouTube)
mk.RunBrowserRelogin=Отвори прелистувач за ПОВТОРНА најава на сајтови (Gmail, Facebook, YouTube)
mk.ReloginNote=ВАЖНО (надградба): Помошник сега користи свој нов прелистувач Brave наместо Chrome, па најавите од претходно НЕ важат. Еднаш најавете се повторно на Gmail, Facebook и YouTube (точка 1 подолу).%n%n
mk.RunConnectors=Отвори ги врските на Claude (Gmail, Календар, Drive)
mk.RunApp=Стартувај го Помошник
mk.IconApp=Помошник
mk.IconBrowser=Помошник – најава на сајтови
mk.IconCheck=Помошник – проверка
mk.IconContacts=Помошник – контакти
mk.IconProfile=Помошник – податоци за него
mk.IconUninstall=Деинсталирај го Помошник
mk.TaskNvdaMk=Постави го NVDA на македонски јазик (интерфејс и глас)
mk.UninstallDeleteData=Дали да се избришат и поставките, најавите на сајтовите (Gmail, Facebook, YouTube) и дневниците на Помошник?%n%nИзберете „Не“ ако Помошник ќе се инсталира повторно.

[Tasks]
Name: "nvdamk"; Description: "{cm:TaskNvdaMk}"

[Files]
Source: "{#AppDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\vendor\nvda\nvdaControllerClient.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\vendor\nvda\license.txt"; DestDir: "{app}\licenses"; DestName: "nvdaControllerClient-license.txt"; Flags: ignoreversion skipifsourcedoesntexist
Source: "..\agent\*"; DestDir: "{app}\agent"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "install-deps.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
; The NVDA add-on "Pomoshnik Bridge" (built by build.ps1); install-deps.ps1 installs it into NVDA's add-ons folder.
Source: "..\dist\pomoshnikBridge.nvda-addon"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "check.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "..\README-SETUP.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\{cm:IconApp}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\{cm:IconBrowser}"; Filename: "{app}\{#AppExe}"; Parameters: "--open-browser-profile"; WorkingDir: "{app}"
Name: "{group}\{cm:IconCheck}"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\setup\check.ps1"""; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExe}"
Name: "{group}\{cm:IconContacts}"; Filename: "{app}\{#AppExe}"; Parameters: "--edit-contacts"; WorkingDir: "{app}"
Name: "{group}\{cm:IconProfile}"; Filename: "{app}\{#AppExe}"; Parameters: "--edit-profile"; WorkingDir: "{app}"
Name: "{group}\{cm:IconUninstall}"; Filename: "{uninstallexe}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Pomoshnik"; ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--open-browser-profile"; Description: "{code:RunBrowserDescription}"; Flags: postinstall nowait skipifsilent
; Connectors are per Claude account: the helper connects Gmail/Calendar/Drive on claude.ai in his normal browser.
Filename: "https://claude.ai/settings/connectors"; Description: "{cm:RunConnectors}"; Flags: postinstall shellexec nowait skipifsilent
; Setup's own environment predates Node.js/uv/Claude being installed; Pomoshnik.exe rebuilds PATH
; from the registry at start-up (AppPaths.RefreshPathFromRegistry), so starting it directly is fine.
Filename: "{app}\{#AppExe}"; Description: "{cm:RunApp}"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM {#AppExe}"; Flags: runhidden; RunOnceId: "StopPomoshnik"

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
var
  KeyPage: TInputQueryWizardPage;
  HelperPage: TInputQueryWizardPage;
  ElevenLabsKey: String;
  KeyAlreadySaved: Boolean;

{ True if %APPDATA%\Pomoshnik\settings.json already holds a non-empty protected key. }
function SettingsHasKey(): Boolean;
var
  Raw: AnsiString;
  S: String;
  P: Integer;
begin
  Result := False;
  if not LoadStringFromFile(ExpandConstant('{userappdata}\Pomoshnik\settings.json'), Raw) then
    Exit;
  S := String(Raw);
  P := Pos('"elevenLabsKeyProtected"', S);
  if P = 0 then
    Exit;
  S := Copy(S, P + Length('"elevenLabsKeyProtected"'), MaxInt);
  P := Pos('"', S);                       { opening quote of the value }
  if P = 0 then
    Exit;
  S := Copy(S, P + 1, MaxInt);
  Result := (Length(S) > 0) and (S[1] <> '"');
end;

{ Removes spaces, quotes and line breaks a helper might paste along with the key. }
function CleanKey(const Value: String): String;
var
  I: Integer;
  C: Char;
begin
  Result := '';
  for I := 1 to Length(Value) do
  begin
    C := Value[I];
    if (C <> ' ') and (C <> '"') and (C <> '''') and (C <> #9) and (C <> #10) and (C <> #13) then
      Result := Result + C;
  end;
end;

{ An upgrade from a version that used Google Chrome: %LOCALAPPDATA%\Pomoshnik\chrome-profile exists and
  brave-profile does not yet (decided before the files are installed). Once Brave is installed the app uses the new
  brave-profile, where he is not signed in to any site: the finish page asks the helper to sign in again once. }
var
  UpgradeFromChromeProfile: Boolean;

function BraveInstalled(): Boolean;
var
  Path: String;
begin
  Result := RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\brave.exe', '', Path) and FileExists(Path);
  if not Result then
    Result := RegQueryStringValue(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\brave.exe', '', Path) and FileExists(Path);
  if not Result then
    Result := FileExists(ExpandConstant('{commonpf64}\BraveSoftware\Brave-Browser\Application\brave.exe')) or
              FileExists(ExpandConstant('{commonpf32}\BraveSoftware\Brave-Browser\Application\brave.exe')) or
              FileExists(ExpandConstant('{localappdata}\BraveSoftware\Brave-Browser\Application\brave.exe'));
end;

function NeedsRelogin(): Boolean;
begin
  Result := UpgradeFromChromeProfile and BraveInstalled();
end;

function RunBrowserDescription(Param: String): String;
begin
  if NeedsRelogin() then
    Result := CustomMessage('RunBrowserRelogin')
  else
    Result := CustomMessage('RunBrowser');
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and NeedsRelogin() then
  begin
    Log('Upgrade from the Chrome profile: asking for a new sign-in in Brave');
    WizardForm.FinishedLabel.Caption := CustomMessage('ReloginNote') + WizardForm.FinishedLabel.Caption;
    WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
    WizardForm.RunList.Top := WizardForm.FinishedLabel.Top + WizardForm.FinishedLabel.Height + ScaleY(8);
  end;
end;

{ The Brave policies install-deps.ps1 sets (HKCU\Software\Policies\BraveSoftware\Brave): removed on uninstall,
  only where they still hold the value Pomoshnik set. }
procedure RemoveBravePolicy(const Name: String; Value: Cardinal);
var
  Current: Cardinal;
begin
  if RegQueryDWordValue(HKCU, 'Software\Policies\BraveSoftware\Brave', Name, Current) and (Current = Value) then
    RegDeleteValue(HKCU, 'Software\Policies\BraveSoftware\Brave', Name);
end;

procedure RemoveBravePolicies();
begin
  RemoveBravePolicy('BraveRewardsDisabled', 1);
  RemoveBravePolicy('BraveWalletDisabled', 1);
  RemoveBravePolicy('BraveVPNDisabled', 1);
  RemoveBravePolicy('BraveAIChatEnabled', 0);
  RemoveBravePolicy('BraveNewsDisabled', 1);
  RemoveBravePolicy('BraveTalkDisabled', 1);
  RemoveBravePolicy('BravePlaylistEnabled', 0);
  RemoveBravePolicy('TorDisabled', 1);
  RegDeleteKeyIfEmpty(HKCU, 'Software\Policies\BraveSoftware\Brave');
  RegDeleteKeyIfEmpty(HKCU, 'Software\Policies\BraveSoftware');
end;

procedure StopRunningApp();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log('taskkill Pomoshnik.exe: ' + IntToStr(ResultCode));
end;

procedure InitializeWizard();
var
  Text: String;
begin
  KeyAlreadySaved := SettingsHasKey();
  UpgradeFromChromeProfile := DirExists(ExpandConstant('{localappdata}\Pomoshnik\chrome-profile')) and
                              not DirExists(ExpandConstant('{localappdata}\Pomoshnik\brave-profile'));
  Log('Upgrade from the Chrome profile: ' + IntToStr(Ord(UpgradeFromChromeProfile)));
  Text := CustomMessage('KeyPageText');
  if KeyAlreadySaved then
    Text := Text + CustomMessage('KeyPageAlreadySaved');
  KeyPage := CreateInputQueryPage(wpWelcome, CustomMessage('KeyPageCaption'), CustomMessage('KeyPageDescription'), Text);
  KeyPage.Add(CustomMessage('KeyPagePrompt'), True);
  { Allows unattended installs: PomoshnikSetup.exe /ElevenLabsKey=sk_... }
  KeyPage.Values[0] := ExpandConstant('{param:ElevenLabsKey|}');

  HelperPage := CreateInputQueryPage(KeyPage.ID, CustomMessage('HelperPageCaption'), CustomMessage('HelperPageDescription'), CustomMessage('HelperPageText'));
  HelperPage.Add(CustomMessage('HelperNamePrompt'), False);
  HelperPage.Add(CustomMessage('HelperPhonePrompt'), False);
  HelperPage.Add(CustomMessage('HelperCityPrompt'), False);
  { Unattended installs: /HelperName=... /HelperPhone=... /City=... }
  HelperPage.Values[0] := ExpandConstant('{param:HelperName|}');
  HelperPage.Values[1] := ExpandConstant('{param:HelperPhone|}');
  HelperPage.Values[2] := ExpandConstant('{param:City|}');
end;

{ Double quotes would break the command line; nothing else needs escaping. }
function NoQuotes(const Value: String): String;
begin
  Result := Trim(Value);
  StringChangeEx(Result, '"', '', True);
end;

{ Pomoshnik.exe --set-profile: writes the helper's name and phone and his city into profile.json (empty = keep). }
procedure ApplyProfile();
var
  ResultCode: Integer;
  Params: String;
begin
  Params := '--set-profile "helperName=' + NoQuotes(HelperPage.Values[0]) + '" "helperPhone=' + NoQuotes(HelperPage.Values[1]) +
            '" "city=' + NoQuotes(HelperPage.Values[2]) + '"';
  if not Exec(ExpandConstant('{app}\{#AppExe}'), Params, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  Log('--set-profile exit code: ' + IntToStr(ResultCode));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = KeyPage.ID then
  begin
    ElevenLabsKey := CleanKey(KeyPage.Values[0]);
    KeyPage.Values[0] := ElevenLabsKey;
    if (ElevenLabsKey = '') and (not KeyAlreadySaved) then
      Result := MsgBox(CustomMessage('KeyEmptyConfirm'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  { Upgrade: a running Pomoshnik (and its Claude/MCP child processes) would lock files. }
  StopRunningApp();
  Sleep(500);
  Result := '';
end;

{ Small modal dialog with a password box, used when ElevenLabs rejected the key. }
function AskForKey(const Prompt: String; var Key: String): Boolean;
var
  Form: TSetupForm;
  Lbl: TNewStaticText;
  Edit: TPasswordEdit;
  OKButton, CancelButton: TNewButton;
  W: Integer;
begin
  Result := False;
  Form := CreateCustomForm(ScaleX(440), ScaleY(190), False, True);
  try
    Form.Caption := CustomMessage('KeyDialogCaption');

    Lbl := TNewStaticText.Create(Form);
    Lbl.Parent := Form;
    Lbl.Left := ScaleX(12);
    Lbl.Top := ScaleY(12);
    Lbl.Width := Form.ClientWidth - ScaleX(24);
    Lbl.AutoSize := False;
    Lbl.WordWrap := True;
    Lbl.Height := ScaleY(100);
    Lbl.Caption := Prompt;

    Edit := TPasswordEdit.Create(Form);
    Edit.Parent := Form;
    Edit.Left := ScaleX(12);
    Edit.Top := ScaleY(118);
    Edit.Width := Form.ClientWidth - ScaleX(24);
    Edit.Text := '';

    OKButton := TNewButton.Create(Form);
    OKButton.Parent := Form;
    OKButton.Caption := CustomMessage('BtnOk');
    OKButton.ModalResult := mrOk;
    OKButton.Default := True;

    CancelButton := TNewButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.Caption := CustomMessage('BtnCancel');
    CancelButton.ModalResult := mrCancel;
    CancelButton.Cancel := True;

    W := Form.CalculateButtonWidth([OKButton.Caption, CancelButton.Caption]);
    OKButton.Width := W;
    CancelButton.Width := W;
    OKButton.Height := ScaleY(23);
    CancelButton.Height := ScaleY(23);
    CancelButton.Left := Form.ClientWidth - ScaleX(12) - W;
    OKButton.Left := CancelButton.Left - ScaleX(8) - W;
    OKButton.Top := Form.ClientHeight - ScaleY(23 + 12);
    CancelButton.Top := OKButton.Top;

    Form.ActiveControl := Edit;
    Form.FlipAndCenterIfNeeded(True, WizardForm, False);

    if Form.ShowModal() = mrOk then
    begin
      Key := CleanKey(Edit.Text);
      Result := Key <> '';
    end;
  finally
    Form.Free();
  end;
end;

{ Runs install-deps.ps1 in a visible console and waits. On failure: retry or continue. }
procedure RunDependencies();
var
  PowerShell, Params, Msg: String;
  ResultCode: Integer;
  Again: Boolean;
begin
  PowerShell := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  Params := '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\setup\install-deps.ps1') + '"';
  if WizardSilent() then
    Params := Params + ' -NoPause'
  else
    Params := Params + ' -PauseOnError';
  if WizardIsTaskSelected('nvdamk') then
    Params := Params + ' -SetNvdaMacedonian';

  repeat
    Again := False;
    WizardForm.StatusLabel.Caption := CustomMessage('StatusDeps');
    if not Exec(PowerShell, Params, ExpandConstant('{app}'), SW_SHOW, ewWaitUntilTerminated, ResultCode) then
      ResultCode := -1;
    Log('install-deps.ps1 exit code: ' + IntToStr(ResultCode));
    if (ResultCode <> 0) and (not WizardSilent()) then
    begin
      if ResultCode = 2 then
        Msg := CustomMessage('DepsLoginFailed')
      else
        Msg := FmtMessage(CustomMessage('DepsFailed'), [ExpandConstant('{localappdata}\Pomoshnik\logs\install.log')]);
      Again := TaskDialogMsgBox(CustomMessage('DepsFailedTitle'), Msg, mbError, MB_YESNO, [CustomMessage('BtnRetry'), CustomMessage('BtnContinue')], 0) = IDYES;
    end;
  until not Again;
end;

{ Pomoshnik.exe --set-elevenlabs-key <key>: 0 ok, 2 key rejected, 3 network error. }
procedure ApplyElevenLabsKey();
var
  ResultCode: Integer;
  Key: String;
  Done: Boolean;
begin
  Key := ElevenLabsKey;
  if Key = '' then
    Exit;
  repeat
    Done := True;
    WizardForm.StatusLabel.Caption := CustomMessage('StatusKey');
    { The key itself is never written to the setup log. }
    if not Exec(ExpandConstant('{app}\{#AppExe}'), '--set-elevenlabs-key "' + Key + '"', ExpandConstant('{app}'),
                SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      ResultCode := -1;
    Log('--set-elevenlabs-key exit code: ' + IntToStr(ResultCode));
    if WizardSilent() then
      Exit;
    case ResultCode of
      0: ;
      2:
        if AskForKey(CustomMessage('KeyRejected'), Key) then
          Done := False
        else
          MsgBox(CustomMessage('KeySkipped'), mbInformation, MB_OK);
      3:
        if TaskDialogMsgBox(CustomMessage('KeyNetworkTitle'), CustomMessage('KeyNetwork'), mbError, MB_YESNO, [CustomMessage('BtnRetry'), CustomMessage('BtnContinue')], 0) = IDYES then
          Done := False
        else
          MsgBox(CustomMessage('KeyNetworkSkipped'), mbInformation, MB_OK);
    else
      MsgBox(FmtMessage(CustomMessage('KeyUnknownError'), [IntToStr(ResultCode), ExpandConstant('{localappdata}\Pomoshnik\logs')]), mbError, MB_OK);
    end;
  until Done;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    RunDependencies();
    ApplyElevenLabsKey();
    ApplyProfile();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Roaming, Local: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  RemoveBravePolicies();
  Roaming := ExpandConstant('{userappdata}\Pomoshnik');
  Local := ExpandConstant('{localappdata}\Pomoshnik');
  if UninstallSilent() or not (DirExists(Roaming) or DirExists(Local)) then
    Exit;
  if MsgBox(CustomMessage('UninstallDeleteData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    DelTree(Roaming, True, True, True);
    DelTree(Local, True, True, True);
  end;
end;
