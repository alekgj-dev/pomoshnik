; *** Inno Setup version 6.5.0+ Macedonian messages ***
;
; Based on the unofficial Macedonian translation for Inno Setup 5.1.11+
; by Bojan Stosevski, M.D., Macedonia
; (https://github.com/jrsoftware/issrc/blob/main/Files/Languages/Unofficial/Macedonian.isl).
;
; Updated for Inno Setup 6.5+ for the Pomoshnik installer: converted to UTF-8,
; obsolete messages removed, messages added since 5.1.11 translated, a few
; spelling fixes (e.g. "Да ли" -> "Дали", "је" -> "ја").
;
; To download user-contributed translations of this file, go to:
;   https://jrsoftware.org/files/istrans/
;
; Note: When translating this text, do not add periods (.) to the end of
; messages that didn't have them already, because on those messages Inno
; Setup adds the periods automatically (appending a period would result in
; two periods being displayed).

[LangOptions]
; The following three entries are very important. Be sure to read and
; understand the '[LangOptions] section' topic in the help file.
LanguageName=Македонски
LanguageID=$042F
LanguageCodePage=1251
; If the language you are translating to requires special font faces or
; sizes, uncomment any of the following entries and change them accordingly.
;DialogFontName=
;DialogFontSize=9
;WelcomeFontName=Segoe UI
;WelcomeFontSize=14

[Messages]

; *** Application titles
SetupAppTitle=Инсталација
SetupWindowTitle=Инсталација - %1
UninstallAppTitle=Деинсталација
UninstallAppFullTitle=%1 Деинсталација

; *** Misc. common
InformationTitle=Информација
ConfirmTitle=Потврди
ErrorTitle=Грешка

; *** SetupLdr messages
SetupLdrStartupMessage=Програмот ќе го инсталира %1. Дали сакате да продолжите?
LdrCannotCreateTemp=Не може да се креира привремена датотека. Инсталацијата е прекината
LdrCannotExecTemp=Не може да се изврши датотеката во привремениот директориум. Инсталацијата е прекината
HelpTextNote=

; *** Startup error messages
LastErrorMessage=%1.%n%nГрешка %2: %3
SetupFileMissing=Датотеката %1 недостасува од инсталацискиот директориум. Ве молиме решете го проблемот или обезбедете нова копија од програмот.
SetupFileCorrupt=Инсталациските датотеки не се читливи. Ве молиме обезбедете нова копија од програмот.
SetupFileCorruptOrWrongVer=Инсталациските датотеки не се читливи или не се компатибилни со оваа верзија на инсталацијата. Ве молиме решете го проблемот или обезбедете нова копија од програмот.
InvalidParameter=Во командната линија е зададен неважечки параметар:%n%n%1
SetupAlreadyRunning=Инсталацијата веќе работи.
WindowsVersionNotSupported=Овој програм не ја поддржува верзијата на Windows на вашиот компјутер.
WindowsServicePackRequired=Овој програм бара %1 Service Pack %2 или понов.
NotOnThisPlatform=Овој програм нема да работи на %1.
OnlyOnThisPlatform=Овој програм мора да работи на %1.
OnlyOnTheseArchitectures=Овој програм може да се инсталира само на верзии на Windows дизајнирани за следните процесорски архитектури:%n%n%1
WinVersionTooLowError=Овој програм бара %1 верзија %2 или понова.
WinVersionTooHighError=Овој програм не може да се инсталира на %1 верзија %2 или понова.
AdminPrivilegesRequired=Мора да бидете најавени како администратор кога го инсталирате овој програм.
PowerUserPrivilegesRequired=Мора да бидете најавени како администратор или како член на групата Power Users кога го инсталирате овој програм.
SetupAppRunningError=Инсталацијата откри дека %1 моментално работи.%n%nВе молиме затворете го, а потоа притиснете Прифати за да продолжите, или Откажи за да излезете.
UninstallAppRunningError=Деинсталацијата откри дека %1 моментално работи.%n%nВе молиме затворете го, а потоа притиснете Прифати за да продолжите, или Откажи за да излезете.

; *** Startup questions
PrivilegesRequiredOverrideTitle=Изберете начин на инсталација
PrivilegesRequiredOverrideInstruction=Изберете начин на инсталација
PrivilegesRequiredOverrideText1=%1 може да се инсталира за сите корисници (потребни се администраторски права) или само за вас.
PrivilegesRequiredOverrideText2=%1 може да се инсталира само за вас или за сите корисници (потребни се администраторски права).
PrivilegesRequiredOverrideAllUsers=Инсталирај за &сите корисници
PrivilegesRequiredOverrideAllUsersRecommended=Инсталирај за &сите корисници (препорачано)
PrivilegesRequiredOverrideCurrentUser=Инсталирај само за &мене
PrivilegesRequiredOverrideCurrentUserRecommended=Инсталирај само за &мене (препорачано)

; *** Misc. errors
ErrorCreatingDir=Инсталацијата не можеше да го креира директориумот "%1"
ErrorTooManyFilesInDir=Инсталацијата не можеше да креира датотека во директориумот "%1" затоа што содржи премногу датотеки

; *** Setup common messages
ExitSetupTitle=Излези од инсталацијата
ExitSetupMessage=Инсталацијата не е завршена. Ако прекинете сега, програмот нема да биде инсталиран.%n%nМожете да ја стартувате инсталацијата друг пат и да ја завршите.%n%nДа се излезе од инсталацијата?
AboutSetupMenuItem=&За инсталацијата...
AboutSetupTitle=За инсталацијата
AboutSetupMessage=%1 верзија %2%n%3%n%n%1 домашна страница:%n%4
AboutSetupNote=
TranslatorNote=

; *** Buttons
ButtonBack=< &Назад
ButtonNext=&Следно >
ButtonInstall=&Инсталирај
ButtonOK=Прифати
ButtonCancel=Откажи
ButtonYes=&Да
ButtonYesToAll=Да за &сите
ButtonNo=&Не
ButtonNoToAll=Н&е за сите
ButtonFinish=&Заврши
ButtonBrowse=&Барај...
ButtonWizardBrowse=Б&арај...
ButtonNewFolder=&Направи нов директориум

; *** "Select Language" dialog messages
SelectLanguageTitle=Изберете јазик за инсталацијата
SelectLanguageLabel=Изберете јазик што ќе се користи за време на инсталацијата.

; *** Common wizard text
ClickNext=Притиснете Следно за да продолжите, или Откажи за да излезете од инсталацијата.
BeveledLabel=
BrowseDialogTitle=Барај директориум
BrowseDialogLabel=Изберете директориум од листата, потоа притиснете Прифати.
NewFolderName=Нов директориум

; *** "Welcome" wizard page
WelcomeLabel1=Добредојдовте во инсталацијата на [name]
WelcomeLabel2=Оваа програма ќе го инсталира [name/ver] на вашиот компјутер.%n%nПрепорачливо е да ги затворите сите други програми пред да продолжите.

; *** "Password" wizard page
WizardPassword=Лозинка
PasswordLabel1=Инсталацијата е заштитена со лозинка.
PasswordLabel3=Ве молиме впишете ја лозинката, потоа притиснете Следно за да продолжите. Лозинката разликува мали и големи букви.
PasswordEditLabel=&Лозинка:
IncorrectPassword=Лозинката што ја впишавте не е точна. Ве молиме обидете се повторно.

; *** "License Agreement" wizard page
WizardLicense=Договор за лиценца
LicenseLabel=Ве молиме прочитајте ја следната важна информација пред да продолжите.
LicenseLabel3=Ве молиме прочитајте го следниов договор за лиценца. Мора да ги прифатите условите од договорот пред да продолжите со инсталацијата.
LicenseAccepted=&Го прифаќам договорот
LicenseNotAccepted=&Не го прифаќам договорот

; *** "Information" wizard pages
WizardInfoBefore=Информација
InfoBeforeLabel=Ве молиме прочитајте ја следната важна информација пред да продолжите.
InfoBeforeClickLabel=Кога сте подготвени да продолжите со инсталацијата, притиснете Следно.
WizardInfoAfter=Информација
InfoAfterLabel=Ве молиме прочитајте ја следната важна информација пред да продолжите.
InfoAfterClickLabel=Кога сте подготвени да продолжите со инсталацијата, притиснете Следно.

; *** "User Information" wizard page
WizardUserInfo=Податоци за корисникот
UserInfoDesc=Ве молиме внесете ги вашите податоци.
UserInfoName=&Име на корисникот:
UserInfoOrg=&Организација:
UserInfoSerial=&Сериски број:
UserInfoNameRequired=Мора да внесете име.

; *** "Select Destination Location" wizard page
WizardSelectDir=Изберете локација
SelectDirDesc=Каде да се инсталира [name]?
SelectDirLabel3=Инсталацијата ќе го инсталира [name] во следниот директориум.
SelectDirBrowseLabel=За да продолжите, притиснете Следно. Ако сакате да изберете друг директориум, притиснете Барај.
DiskSpaceGBLabel=Потребни се најмалку [gb] GB слободен простор на дискот.
DiskSpaceMBLabel=Потребни се најмалку [mb] MB слободен простор на дискот.
CannotInstallToNetworkDrive=Инсталацијата не може да инсталира на мрежен диск.
CannotInstallToUNCPath=Инсталацијата не може да инсталира на UNC патека.
InvalidPath=Мора да ја внесете целата патека заедно со буквата на дискот; на пример:%n%nC:\APP%n%nили UNC патека во форма:%n%n\\server\share
InvalidDrive=Дискот или мрежната патека што ја избравте не постои или не е достапна. Ве молиме изберете друг.
DiskSpaceWarningTitle=Нема доволно слободен простор на дискот
DiskSpaceWarning=На инсталацијата ѝ требаат најмалку %1 KB слободен простор, но избраниот диск има само %2 KB.%n%nДали сепак сакате да продолжите?
DirNameTooLong=Името на директориумот или патеката е предолго.
InvalidDirName=Името на директориумот не е важечко.
BadDirName32=Името на директориумот не може да ги содржи следните знаци:%n%n%1
DirExistsTitle=Директориумот постои
DirExists=Директориумот:%n%n%1%n%nвеќе постои. Дали сепак сакате да инсталирате во него?
DirDoesntExistTitle=Директориумот не постои
DirDoesntExist=Директориумот:%n%n%1%n%nне постои. Дали сакате да се креира?

; *** "Select Components" wizard page
WizardSelectComponents=Изберете компоненти
SelectComponentsDesc=Кои компоненти да се инсталираат?
SelectComponentsLabel2=Изберете ги компонентите што сакате да се инсталираат; отштиклирајте ги оние што не сакате. Притиснете Следно кога сте подготвени да продолжите.
FullInstallation=Целосна инсталација
; if possible don't translate 'Compact' as 'Minimal' (I mean 'Minimal' in your language)
CompactInstallation=Компактна инсталација
CustomInstallation=Инсталација по избор
NoUninstallWarningTitle=Компонентите постојат
NoUninstallWarning=Инсталацијата откри дека следните компоненти веќе постојат на вашиот компјутер:%n%n%1%n%nАко ги отштиклирате, тие нема да бидат деинсталирани.%n%nДали сепак сакате да продолжите?
ComponentSize1=%1 KB
ComponentSize2=%1 MB
ComponentsDiskSpaceGBLabel=Моменталниот избор бара најмалку [gb] GB простор на дискот.
ComponentsDiskSpaceMBLabel=Моменталниот избор бара најмалку [mb] MB простор на дискот.

; *** "Select Additional Tasks" wizard page
WizardSelectTasks=Изберете дополнителни задачи
SelectTasksDesc=Кои дополнителни задачи да се извршат?
SelectTasksLabel2=Изберете ги дополнителните задачи што инсталацијата треба да ги изврши при инсталирањето на [name], потоа притиснете Следно.

; *** "Select Start Menu Folder" wizard page
WizardSelectProgramGroup=Изберете директориум во Старт менито
SelectStartMenuFolderDesc=Каде да се сместат кратенките на програмот?
SelectStartMenuFolderLabel3=Инсталацијата ќе ги креира кратенките на програмот во следниот директориум во Старт менито.
SelectStartMenuFolderBrowseLabel=За да продолжите, притиснете Следно. Ако сакате да изберете друг директориум, притиснете Барај.
MustEnterGroupName=Мора да внесете име на директориум.
GroupNameTooLong=Името на директориумот или патеката е предолго.
InvalidGroupName=Името на директориумот не е важечко.
BadGroupName=Името на директориумот не може да ги содржи следните знаци:%n%n%1
NoProgramGroupCheck2=&Не креирај директориум во Старт менито

; *** "Ready to Install" wizard page
WizardReady=Подготвено за инсталација
ReadyLabel1=Инсталацијата е подготвена да започне со инсталирање на [name] на вашиот компјутер.
ReadyLabel2a=Притиснете Инсталирај за да продолжите со инсталацијата, или Назад ако сакате да направите измени.
ReadyLabel2b=Притиснете Инсталирај за да продолжите со инсталацијата.
ReadyMemoUserInfo=Податоци за корисникот:
ReadyMemoDir=Локација:
ReadyMemoType=Вид на инсталација:
ReadyMemoComponents=Избрани компоненти:
ReadyMemoGroup=Директориум во Старт менито:
ReadyMemoTasks=Дополнителни задачи:

; *** TDownloadWizardPage wizard page and DownloadTemporaryFile
DownloadingLabel2=Преземање датотеки...
ButtonStopDownload=&Запри го преземањето
StopDownload=Дали сте сигурни дека сакате да го запрете преземањето?
ErrorDownloadAborted=Преземањето е прекинато
ErrorDownloadFailed=Преземањето не успеа: %1 %2
ErrorDownloadSizeFailed=Не може да се дознае големината: %1 %2
ErrorProgress=Неважечки напредок: %1 од %2
ErrorFileSize=Неважечка големина на датотека: се очекуваше %1, пронајдено %2

; *** TExtractionWizardPage wizard page and ExtractArchive
ExtractingLabel=Распакување датотеки...
ButtonStopExtraction=&Запри го распакувањето
StopExtraction=Дали сте сигурни дека сакате да го запрете распакувањето?
ErrorExtractionAborted=Распакувањето е прекинато
ErrorExtractionFailed=Распакувањето не успеа: %1

; *** Archive extraction failure details
ArchiveIncorrectPassword=Лозинката е погрешна
ArchiveIsCorrupted=Архивата е оштетена
ArchiveUnsupportedFormat=Форматот на архивата не е поддржан

; *** "Preparing to Install" wizard page
WizardPreparing=Подготовка за инсталација
PreparingDesc=Инсталацијата се подготвува да го инсталира [name] на вашиот компјутер.
PreviousInstallNotCompleted=Инсталацијата или деинсталацијата на претходен програм не е завршена. Треба да го рестартирате компјутерот за да се заврши.%n%nПо рестартирањето, стартувајте ја инсталацијата повторно за да го завршите инсталирањето на [name].
CannotContinue=Инсталацијата не може да продолжи. Ве молиме притиснете Откажи за да излезете.
ApplicationsFound=Следните програми користат датотеки што инсталацијата треба да ги ажурира. Препорачано е да дозволите инсталацијата автоматски да ги затвори.
ApplicationsFound2=Следните програми користат датотеки што инсталацијата треба да ги ажурира. Препорачано е да дозволите инсталацијата автоматски да ги затвори. По завршувањето, инсталацијата ќе се обиде повторно да ги стартува.
CloseApplications=&Автоматски затвори ги програмите
DontCloseApplications=&Не ги затворај програмите
ErrorCloseApplications=Инсталацијата не можеше автоматски да ги затвори сите програми. Препорачано е да ги затворите сите програми што користат датотеки што треба да се ажурираат пред да продолжите.
PrepareToInstallNeedsRestart=Инсталацијата мора да го рестартира компјутерот. По рестартирањето, стартувајте ја инсталацијата повторно за да го завршите инсталирањето на [name].%n%nДали сакате да рестартирате сега?

; *** "Installing" wizard page
WizardInstalling=Инсталирање
InstallingLabel=Ве молиме почекајте додека инсталацијата го инсталира [name] на вашиот компјутер.

; *** "Setup Completed" wizard page
FinishedHeadingLabel=Инсталацијата на [name] е завршена
FinishedLabelNoIcons=Инсталацијата заврши со инсталирање на [name] на вашиот компјутер.
FinishedLabel=Инсталацијата заврши со инсталирање на [name] на вашиот компјутер. Програмот може да се стартува преку инсталираните кратенки.
ClickFinish=Притиснете Заврши за да излезете од инсталацијата.
FinishedRestartLabel=За да се заврши инсталацијата на [name], компјутерот мора да се рестартира. Дали сакате да рестартирате сега?
FinishedRestartMessage=За да се заврши инсталацијата на [name], компјутерот мора да се рестартира.%n%nДали сакате да рестартирате сега?
ShowReadmeCheck=Да, сакам да ја видам датотеката ПРОЧИТАЈМЕ
YesRadio=&Да, рестартирај го компјутерот сега
NoRadio=&Не, ќе го рестартирам компјутерот подоцна
; used for example as 'Run MyProg.exe'
RunEntryExec=Стартувај го %1
; used for example as 'View Readme.txt'
RunEntryShellExec=Отвори го %1

; *** "Setup Needs the Next Disk" stuff
ChangeDiskTitle=На инсталацијата ѝ треба следниот диск
SelectDiskLabel2=Ве молиме ставете го дискот %1 и притиснете Прифати.%n%nАко датотеките на овој диск се наоѓаат во друг директориум од прикажаниот подолу, внесете ја точната патека или притиснете Барај.
PathLabel=&Патека:
FileNotInDir2=Датотеката "%1" не може да се најде во "%2". Ве молиме ставете го точниот диск или изберете друг директориум.
SelectDirectoryLabel=Ве молиме наведете ја локацијата на следниот диск.

; *** Installation phase messages
SetupAborted=Инсталацијата не е завршена.%n%nВе молиме решете го проблемот и стартувајте ја инсталацијата повторно.
AbortRetryIgnoreSelectAction=Изберете дејство
AbortRetryIgnoreRetry=&Обиди се повторно
AbortRetryIgnoreIgnore=&Игнорирај ја грешката и продолжи
AbortRetryIgnoreCancel=Откажи ја инсталацијата
RetryCancelSelectAction=Изберете дејство
RetryCancelRetry=&Обиди се повторно
RetryCancelCancel=Откажи

; *** Installation status messages
StatusClosingApplications=Затворање програми...
StatusCreateDirs=Креирање директориуми...
StatusExtractFiles=Распакување датотеки...
StatusDownloadFiles=Преземање датотеки...
StatusCreateIcons=Креирање кратенки...
StatusCreateIniEntries=Креирање INI записи...
StatusCreateRegistryEntries=Креирање записи во регистарот...
StatusRegisterFiles=Регистрирање датотеки...
StatusSavingUninstall=Зачувување информации за деинсталација...
StatusRunProgram=Завршување на инсталацијата...
StatusRestartingApplications=Повторно стартување на програмите...
StatusRollback=Враќање на промените...

; *** Misc. errors
ErrorInternal2=Внатрешна грешка: %1
ErrorFunctionFailedNoCode=%1 не успеа
ErrorFunctionFailed=%1 не успеа; код %2
ErrorFunctionFailedWithMessage=%1 не успеа; код %2.%n%3
ErrorExecutingProgram=Не може да се изврши датотеката:%n%1

; *** Registry errors
ErrorRegOpenKey=Грешка при отворање на клучот во регистарот:%n%1\%2
ErrorRegCreateKey=Грешка при креирање на клучот во регистарот:%n%1\%2
ErrorRegWriteKey=Грешка при запишување во клучот во регистарот:%n%1\%2

; *** INI errors
ErrorIniEntry=Грешка при креирање INI запис во датотеката "%1".

; *** File copying errors
FileAbortRetryIgnoreSkipNotRecommended=&Прескокни ја оваа датотека (не се препорачува)
FileAbortRetryIgnoreIgnoreNotRecommended=&Игнорирај ја грешката и продолжи (не се препорачува)
SourceIsCorrupted=Изворната датотека е оштетена
SourceDoesntExist=Изворната датотека "%1" не постои
SourceVerificationFailed=Проверката на изворната датотека не успеа: %1
VerificationSignatureDoesntExist=Датотеката со потпис "%1" не постои
VerificationSignatureInvalid=Датотеката со потпис "%1" не е важечка
VerificationKeyNotFound=Датотеката со потпис "%1" користи непознат клуч
VerificationFileNameIncorrect=Името на датотеката не е точно
VerificationFileTagIncorrect=Ознаката на датотеката не е точна
VerificationFileSizeIncorrect=Големината на датотеката не е точна
VerificationFileHashIncorrect=Хашот на датотеката не е точен
ExistingFileReadOnly2=Постојната датотека не можеше да се замени затоа што е означена само за читање.
ExistingFileReadOnlyRetry=&Отстрани го атрибутот „само за читање“ и обиди се повторно
ExistingFileReadOnlyKeepExisting=&Задржи ја постојната датотека
ErrorReadingExistingDest=Се појави грешка при читање на постојната датотека:
FileExistsSelectAction=Изберете дејство
FileExists2=Датотеката веќе постои.
FileExistsOverwriteExisting=&Замени ја постојната датотека
FileExistsKeepExisting=&Задржи ја постојната датотека
FileExistsOverwriteOrKeepAll=&Направи го истото и за следните случаи
ExistingFileNewerSelectAction=Изберете дејство
ExistingFileNewer2=Постојната датотека е понова од онаа што инсталацијата сака да ја инсталира.
ExistingFileNewerOverwriteExisting=&Замени ја постојната датотека
ExistingFileNewerKeepExisting=&Задржи ја постојната датотека (препорачано)
ExistingFileNewerOverwriteOrKeepAll=&Направи го истото и за следните случаи
ErrorChangingAttr=Се појави грешка при менување на атрибутите на постојната датотека:
ErrorCreatingTemp=Се појави грешка при креирање датотека во целниот директориум:
ErrorReadingSource=Се појави грешка при читање на изворната датотека:
ErrorCopying=Се појави грешка при копирање на датотеката:
ErrorDownloading=Се појави грешка при преземање на датотеката:
ErrorExtracting=Се појави грешка при распакување на архивата:
ErrorReplacingExistingFile=Се појави грешка при замена на постојната датотека:
ErrorRestartReplace=RestartReplace не успеа:
ErrorRenamingTemp=Се појави грешка при преименување на датотека во целниот директориум:
ErrorRegisterServer=Не може да се регистрира DLL/OCX: %1
ErrorRegSvr32Failed=RegSvr32 не успеа, излезен код %1
ErrorRegisterTypeLib=Не може да се регистрира библиотеката на типови: %1

; *** Uninstall display name markings
; used for example as 'My Program (32-bit)'
UninstallDisplayNameMark=%1 (%2)
; used for example as 'My Program (32-bit, All users)'
UninstallDisplayNameMarks=%1 (%2, %3)
UninstallDisplayNameMark32Bit=32-битна
UninstallDisplayNameMark64Bit=64-битна
UninstallDisplayNameMarkAllUsers=Сите корисници
UninstallDisplayNameMarkCurrentUser=Тековен корисник

; *** Post-installation errors
ErrorOpeningReadme=Се појави грешка при отворање на датотеката ПРОЧИТАЈМЕ.
ErrorRestartingComputer=Инсталацијата не можеше да го рестартира компјутерот. Ве молиме направете го тоа рачно.

; *** Uninstaller messages
UninstallNotFound=Датотеката "%1" не постои. Не може да се деинсталира.
UninstallOpenError=Датотеката "%1" не може да се отвори. Не може да се деинсталира
UninstallUnsupportedVer=Дневникот за деинсталација "%1" е во формат што оваа верзија на деинсталерот не го препознава. Не може да се деинсталира
UninstallUnknownEntry=Непознат запис (%1) е пронајден во дневникот за деинсталација
ConfirmUninstall=Дали сте сигурни дека сакате целосно да го отстраните %1 и сите негови компоненти?
UninstallOnlyOnWin64=Оваа инсталација може да се деинсталира само на 64-битен Windows.
OnlyAdminCanUninstall=Оваа инсталација може да ја отстрани само корисник со администраторски права.
UninstallStatusLabel=Ве молиме почекајте додека %1 се отстранува од вашиот компјутер.
UninstalledAll=%1 е успешно отстранет од вашиот компјутер.
UninstalledMost=Деинсталацијата на %1 е завршена.%n%nНекои делови не можеа да се отстранат. Можете да ги отстраните рачно.
UninstalledAndNeedsRestart=За да се заврши деинсталацијата на %1, компјутерот мора да се рестартира.%n%nДали сакате да рестартирате сега?
UninstallDataCorrupted=Датотеката "%1" е оштетена. Не може да се деинсталира

; *** Uninstallation phase messages
ConfirmDeleteSharedFileTitle=Да се отстрани заедничката датотека?
ConfirmDeleteSharedFile2=Системот покажува дека следната заедничка датотека повеќе не ја користи ниту еден програм. Дали сакате деинсталацијата да ја отстрани?%n%nАко некој програм сепак ја користи, тој можеби нема да работи правилно. Ако не сте сигурни, изберете Не. Оставањето на датотеката нема да му наштети на системот.
SharedFileNameLabel=Име на датотека:
SharedFileLocationLabel=Локација:
WizardUninstalling=Статус на деинсталацијата
StatusUninstalling=Деинсталирање на %1...

; *** Shutdown block reasons
ShutdownBlockReasonInstallingApp=Се инсталира %1.
ShutdownBlockReasonUninstallingApp=Се деинсталира %1.

; The custom messages below aren't used by Setup itself, but if you make
; use of them in your scripts, you'll want to translate them.

[CustomMessages]

NameAndVersion=%1 верзија %2
AdditionalIcons=Дополнителни кратенки:
CreateDesktopIcon=Креирај кратенка на &работната површина
CreateQuickLaunchIcon=Креирај кратенка за &брзо стартување
ProgramOnTheWeb=%1 на интернет
UninstallProgram=Деинсталирај го %1
LaunchProgram=Стартувај го %1
AssocFileExtension=&Поврзи го %1 со наставката %2
AssocingFileExtension=Поврзување на %1 со наставката %2...
AutoStartProgramGroupDescription=Автоматско стартување:
AutoStartProgram=Автоматски стартувај го %1
AddonHostProgramNotFound=%1 не може да се најде во избраниот директориум.%n%nДали сепак сакате да продолжите?
