; ============================================================================
; SideDeck — скрипт установщика Inno Setup 7.1.1
; ============================================================================
; Как устроено (коротко):
;   • Inno Setup копирует файлы в C:\Program Files\SideDeck, делает ярлыки и удаление
;     в «Программах и компонентах».
;   • Всё «системное» (драйверы, брандмауэр, автозапуск) делает сам SideDeck.exe командами
;     «SideDeck.exe --setup <действие>» — этот код на C#, у него есть тесты. Установщик только
;     вызывает команды и смотрит на код возврата: 0 — готово, 3010 — готово, но нужна перезагрузка,
;     другое — ошибка (показываем подсказку, установка продолжается).
;   • Подробный лог команд пишет SideDeck: C:\ProgramData\SideDeck\setup.log.
;     ВАЖНО: папку {commonappdata}\SideDeck установщик НЕ создаёт (никаких [Dirs]) — SideDeck
;     создаёт её сам с защищёнными правами и проверяет их; чужая папка = лог не пишется.
;
; Собирать не руками, а скриптом installer\build.ps1 — он готовит папку build\stage\SideDeck
; (exe, adb, драйверы, APK, лицензии) и вызывает компилятор:
;   tools\innosetup\ISCC.exe /DAppVersion=0.6.0 installer\SideDeck.iss
;
; Файл сохранён в UTF-8 с BOM: так Inno Setup правильно читает русские буквы.
; ============================================================================

; ---------- Параметры сборки (передаются из build.ps1 через /Dимя=значение) ----------
; #ifndef — «если не задано снаружи». SourcePath — папка, где лежит этот .iss (installer\).
#ifndef AppVersion
  #error Не задана версия. Собирайте через installer\build.ps1 или передайте /DAppVersion=0.6.0
#endif
#ifndef StageDir
  #define StageDir AddBackslash(SourcePath) + "..\build\stage\SideDeck"
#endif
#ifndef OutputDir
  #define OutputDir AddBackslash(SourcePath) + "..\release"
#endif

; Проверки ещё при компиляции: без этих файлов установщик получился бы «пустым» — лучше сразу ошибка.
#if !FileExists(StageDir + "\SideDeck.exe")
  #error Нет SideDeck.exe в папке сборки — сначала dotnet publish (build.ps1 делает это сам)
#endif
#if !FileExists(StageDir + "\android\SideDeck.apk")
  #error Нет android\SideDeck.apk в папке сборки — сначала gradlew assembleRelease (build.ps1)
#endif
#if !FileExists(StageDir + "\drivers\vdd\MttVDD.inf")
  #error Нет drivers\vdd\MttVDD.inf — драйвер VDD должен лежать в tools\vdd\VirtualDisplayDriver
#endif
#if !FileExists(StageDir + "\drivers\pawnio\PawnIO_setup.exe")
  #error Нет drivers\pawnio\PawnIO_setup.exe — установщик PawnIO должен лежать в tools\pawnio
#endif

[Setup]
; AppId — «паспорт» программы для Windows. По нему установщик находит старую версию при обновлении,
; а «Программы и компоненты» — запись для удаления. НЕ МЕНЯТЬ НИКОГДА: другой GUID = другая программа,
; обновление поставит вторую копию рядом. Двойная {{ в начале — так в Inno пишется одна фигурная скобка.
AppId={{807E0A0D-A48C-431D-914F-00EF9902638D}
AppName=SideDeck
AppVersion={#AppVersion}
AppVerName=SideDeck {#AppVersion}
AppPublisher=SideDeck contributors
AppCopyright=Copyright (c) 2026 SideDeck contributors
; Версия в свойствах самого Setup.exe (Свойства → Подробно).
VersionInfoVersion={#AppVersion}
VersionInfoDescription=SideDeck {#AppVersion} Setup

; Ставим для всех пользователей в Program Files — нужен админ (драйверам и автозапуску он нужен всё равно).
PrivilegesRequired=admin
; Только 64-битная Windows (SideDeck.exe собран под win-x64). x64compatible — это x64 и ARM64 с эмуляцией x64.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004 и новее — как в SideDeck.Pc.csproj (SupportedOSPlatformVersion 10.0.19041).
MinVersion=10.0.19041
; {autopf} в 64-битном режиме = C:\Program Files.
DefaultDirName={autopf}\SideDeck
; Папку выбирают только при первой установке; при обновлении берётся прежняя (страница скрыта).
DisableDirPage=auto
; Группа в «Пуске» не нужна — один ярлык прямо в «Пуске».
DisableProgramGroupPage=yes
UninstallDisplayName=SideDeck
UninstallDisplayIcon={app}\SideDeck.exe
; Иконка самого Setup.exe (и окна установки) — та же, что у SideDeck.exe.
SetupIconFile=..\pc\SideDeck.Pc\Assets\SideDeck.ico

; Если файл занят (SideDeck не закрылся), Inno сам предложит закрыть программу (Restart Manager) —
; это запасной вариант, основной — PrepareToInstall ниже. Перезапускать сам Inno не будет: SideDeck
; запускаем мы в конце (через задачу Планировщика, с правами админа).
CloseApplications=yes
RestartApplications=no

; Лог самого установщика (%TEMP%\Setup Log ГГГГ-ММ-ДД #NNN.txt) — туда же попадает вывод команд --setup.
SetupLogging=yes

; Результат: release\SideDeck-<версия>-Setup.exe
OutputDir={#OutputDir}
OutputBaseFilename=SideDeck-{#AppVersion}-Setup
; lzma2 + «сплошное» сжатие: все файлы одним потоком — установщик меньше.
Compression=lzma2/normal
SolidCompression=yes
; Современный вид, светлая/тёмная тема — как в Windows.
WizardStyle=modern dynamic
; Окно выбора языка — только если язык Windows не русский и не английский.
ShowLanguageDialog=auto

[Languages]
; Первый в списке — язык «по умолчанию», если язык Windows не совпал ни с одним: для незнакомцев
; с GitHub это лучше английский. На русской Windows сам выберется русский (по языку интерфейса).
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
; Последнее окно удаления: добавляем строку «настройки сохранены». %1 — имя программы,
; %n — перевод строки, %% — знак процента (в сообщениях с аргументами % пишется дважды).
english.UninstalledAll=%1 was successfully removed from your computer.%n%nYour SideDeck settings in %%APPDATA%%\SideDeck were kept. You can delete that folder manually if you don't need them.
russian.UninstalledAll=Программа %1 была полностью удалена с вашего компьютера.%n%nНастройки SideDeck в папке %%APPDATA%%\SideDeck сохранены. Если они не нужны, папку можно удалить вручную.
english.UninstalledMost=%1 uninstall complete.%n%nSome elements could not be removed. These can be removed manually.%n%nYour SideDeck settings in %%APPDATA%%\SideDeck were kept.
russian.UninstalledMost=Деинсталляция %1 завершена.%n%nЧасть элементов не удалось удалить. Вы можете удалить их самостоятельно.%n%nНастройки SideDeck в папке %%APPDATA%%\SideDeck сохранены.

[CustomMessages]
; Свои тексты окон на двух языках. В коде берутся через CustomMessage('Имя'),
; в секциях — через {cm:Имя}. %1, %2… — места для подстановки.

; --- Галочки (Tasks) ---
english.GroupComponents=Components:
russian.GroupComponents=Компоненты:
english.TaskVdd=Virtual monitor driver (for the phone's «Second screen» mode)
russian.TaskVdd=Драйвер виртуального монитора (для режима «Второй экран» на телефоне)
english.TaskPawnio=PawnIO sensor driver (CPU temperature)
russian.TaskPawnio=Драйвер датчиков PawnIO (температура процессора)
english.TaskAutostart=Start SideDeck when I sign in to Windows (as administrator: FPS and CPU temperature work)
russian.TaskAutostart=Запускать SideDeck при входе в Windows (с правами администратора — работают FPS и температура процессора)
english.TaskWifi=Wi-Fi access (Windows Firewall rule for private networks only)
russian.TaskWifi=Доступ по Wi-Fi (правило брандмауэра Windows только для частных сетей)

; --- Строка состояния во время установки ---
english.StatusClosing=Closing running SideDeck...
russian.StatusClosing=Закрываю работающий SideDeck...
english.StatusFirewall=Setting up Windows Firewall...
russian.StatusFirewall=Настраиваю брандмауэр Windows...
english.StatusAutostart=Setting up autostart...
russian.StatusAutostart=Настраиваю автозапуск...
english.StatusVdd=Installing the virtual monitor driver (may take up to a minute)...
russian.StatusVdd=Ставлю драйвер виртуального монитора (может занять до минуты)...
english.StatusPawnio=Installing the PawnIO sensor driver...
russian.StatusPawnio=Ставлю драйвер датчиков PawnIO...

; --- Названия шагов для сообщений об ошибке ---
english.NameFirewall=Wi-Fi access (firewall rule)
russian.NameFirewall=Доступ по Wi-Fi (правило брандмауэра)
english.NameAutostart=Autostart
russian.NameAutostart=Автозапуск
english.NameVdd=Virtual monitor driver
russian.NameVdd=Драйвер виртуального монитора
english.NamePawnio=PawnIO sensor driver
russian.NamePawnio=Драйвер датчиков PawnIO

; --- Ошибка шага: %1 — шаг, %2 — «код N» или описание ошибки Windows, %3 — подсказка, %4 — путь к логу ---
english.ExitCodeText=code %1
russian.ExitCodeText=код %1
english.ActionFailed=%1: failed (%2).%n%n%3%n%nSetup will continue. Details: %4
russian.ActionFailed=%1: не получилось (%2).%n%n%3%n%nУстановка продолжится. Подробности: %4
english.HintFirewall=Without the rule Windows may ask about network access on first start — allow it for private networks. USB works without it.
russian.HintFirewall=Без правила Windows может сама спросить про доступ к сети при первом запуске — разрешите для частных сетей. По USB всё работает и без него.
english.HintAutostart=You can turn it on later: right-click the SideDeck icon near the clock → «Автозапуск с Windows» (Autostart).
russian.HintAutostart=Включить можно позже: правый щелчок по значку SideDeck у часов → «Автозапуск с Windows».
english.HintVdd=You can install it later: right-click the SideDeck icon → «Установить драйвер монитора» (Install monitor driver). Everything except «Second screen» works without it.
russian.HintVdd=Поставить можно позже: правый щелчок по значку SideDeck → «Установить драйвер монитора». Всё, кроме «Второго экрана», работает и без него.
english.HintPawnio=You can install it later: right-click the SideDeck icon → «Установить драйвер датчиков» (Install sensor driver), or from https://pawnio.eu. Only CPU temperature needs it.
russian.HintPawnio=Поставить можно позже: правый щелчок по значку SideDeck → «Установить драйвер датчиков» или с сайта https://pawnio.eu. Без него не будет только температуры процессора.

; --- Последнее окно установки ---
english.RunSideDeck=Start SideDeck
russian.RunSideDeck=Запустить SideDeck
english.NoAutostartNote=Without autostart, FPS and CPU temperature only work when SideDeck is started as administrator.
russian.NoAutostartNote=Без автозапуска FPS и температура процессора работают только при запуске SideDeck от имени администратора.

; --- Удаление ---
english.AskRemoveVdd=Remove the virtual monitor driver (Virtual Display Driver)?%n%nIt was installed by SideDeck. ALL virtual monitors of this driver will be removed, including ones you set up with other programs (for example VDD Control).%n%nThe resolution settings file C:\VirtualDisplayDriver\vdd_settings.xml will be kept.
russian.AskRemoveVdd=Удалить драйвер виртуального монитора (Virtual Display Driver)?%n%nЕго ставил SideDeck. Будут удалены ВСЕ виртуальные мониторы этого драйвера — в том числе настроенные другими программами (например, VDD Control).%n%nФайл с разрешениями C:\VirtualDisplayDriver\vdd_settings.xml останется.
english.UninstallStepFailed=%1: failed (%2).%n%nDetails: %3
russian.UninstallStepFailed=%1: не получилось (%2).%n%nПодробности: %3
english.NameAutostartOff=Removing the autostart task «SideDeck» (Task Scheduler)
russian.NameAutostartOff=Удаление задачи автозапуска «SideDeck» (Планировщик заданий)
english.NameFirewallOff=Removing the firewall rules «SideDeck»
russian.NameFirewallOff=Удаление правил брандмауэра «SideDeck»

[Tasks]
; Галочки на странице «Дополнительные задачи». По умолчанию отмечены все, кроме ярлыка на рабочем столе
; (флаг unchecked). Inno запоминает выбор и при обновлении показывает его же.
; Драйверы собраны под x64: на ARM64 (x64-программы там идут через эмуляцию, а драйверы — нет) они не встанут,
; поэтому на ARM64 этих галочек нет совсем (Check: not IsArm64).
Name: "vdd";         Description: "{cm:TaskVdd}";       GroupDescription: "{cm:GroupComponents}"; Check: not IsArm64
Name: "pawnio";      Description: "{cm:TaskPawnio}";    GroupDescription: "{cm:GroupComponents}"; Check: not IsArm64
Name: "autostart";   Description: "{cm:TaskAutostart}"; GroupDescription: "{cm:GroupComponents}"
Name: "wifi";        Description: "{cm:TaskWifi}";      GroupDescription: "{cm:GroupComponents}"
; CreateDesktopIcon и AdditionalIcons — готовые тексты из файлов языков Inno.
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; SideDeck.exe — ПЕРВЫМ: при «сплошном» сжатии файлы распаковываются по порядку, а PrepareToInstall
; достаёт этот exe во временную папку (ExtractTemporaryFile) ещё до установки — первым он достаётся быстро.
; ignoreversion — заменять всегда, не сравнивая версии файлов (иначе «та же версия» могла бы не обновиться).
Source: "{#StageDir}\SideDeck.exe"; DestDir: "{app}"; Flags: ignoreversion
; Нативные библиотеки (.dll) — рядом с exe, а не внутри него. Если бы они были внутри (IncludeNativeLibrariesForSelfExtract),
; .NET при запуске распаковывал бы их в %TEMP%\.net\SideDeck\… — папку обычного пользователя. SideDeck работает с правами
; админа (задача Планировщика), и пользователь мог бы заранее подложить туда свою dll — она загрузилась бы от админа.
; В Program Files файлы меняет только администратор. amd64\ — KernelTraceControl.dll и msdia140.dll из TraceEvent (FPS).
Source: "{#StageDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\amd64\*"; DestDir: "{app}\amd64"; Flags: ignoreversion recursesubdirs
; adb (Android platform-tools) — рядом с exe, его ищет AdbWatcher.
Source: "{#StageDir}\platform-tools\*"; DestDir: "{app}\platform-tools"; Flags: ignoreversion recursesubdirs
; APK и его versionCode — SideDeck сам ставит/обновляет приложение на телефоне по USB.
Source: "{#StageDir}\android\*"; DestDir: "{app}\android"; Flags: ignoreversion
; Драйверы кладём ВСЕГДА (даже без галочек) — чтобы пункты трея «Установить драйвер …» работали позже.
Source: "{#StageDir}\drivers\*"; DestDir: "{app}\drivers"; Flags: ignoreversion recursesubdirs
Source: "{#StageDir}\Лицензии\*"; DestDir: "{app}\Лицензии"; Flags: ignoreversion

[InstallDelete]
; Галочку «ярлык на рабочем столе» сняли при обновлении → убрать ярлык, оставшийся от прошлой установки.
Type: files; Name: "{autodesktop}\SideDeck.lnk"; Tasks: not desktopicon

[Icons]
; {autoprograms} — «Пуск» для всех пользователей, {autodesktop} — рабочий стол (только с галочкой).
Name: "{autoprograms}\SideDeck"; Filename: "{app}\SideDeck.exe"
Name: "{autodesktop}\SideDeck"; Filename: "{app}\SideDeck.exe"; Tasks: desktopicon

[Run]
; Галочка «Запустить SideDeck» в последнем окне. Две строки, показывается одна — выбирает Check:
; 1) автозапуск настроен → запускаем ту же задачу Планировщика (SideDeck стартует с правами админа,
;    как после входа в Windows). runascurrentuser — от имени установщика (админа): так задачу можно
;    запустить наверняка; runhidden — без чёрного окна schtasks.
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN ""SideDeck"""; Description: "{cm:RunSideDeck}"; \
  Flags: postinstall runascurrentuser nowait runhidden skipifsilent; Check: AutostartReady
; 2) автозапуска нет → обычный запуск от имени того, кто запустил установщик (не админа).
Filename: "{app}\SideDeck.exe"; Description: "{cm:RunSideDeck}"; \
  Flags: postinstall runasoriginaluser nowait skipifsilent; Check: not AutostartReady
; 3) Тихая установка (/SILENT, /VERYSILENT — например, обновление скриптом): галочек нет, а SideDeck перед заменой
;    файлов мы закрыли. Если автозапуск настроен — сразу запускаем его снова через ту же задачу, иначе человек остался бы
;    без SideDeck до следующего входа в Windows. Без флага postinstall строка выполняется сама, без галочки;
;    Check пропускает её в обычной (не тихой) установке — там решает галочка выше.
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN ""SideDeck"""; \
  Flags: runascurrentuser nowait runhidden; Check: SilentRestartNeeded

[Code]
// ============================================================================
// Pascal Script — логика установщика. Комментарии в коде Pascal пишутся через // или { }.
// ============================================================================

const
  // Код Windows «успех, но нужна перезагрузка» (ERROR_SUCCESS_REBOOT_REQUIRED) — его отдают драйверы.
  CodeRebootRequired = 3010;

var
  // Задача автозапуска создана успешно в этой установке → в конце запускаем через Планировщик.
  AutostartOk: Boolean;
  // Хоть одна команда вернула 3010 → в конце установки/удаления Inno предложит перезагрузку.
  RebootNeeded: Boolean;
  UninstallRebootNeeded: Boolean;

// ---------- Мелкие помощники ----------

// Путь к логу SideDeck (для текста ошибок). Сам файл и папку создаёт SideDeck.
function SetupLogPath: String;
begin
  Result := ExpandConstant('{commonappdata}\SideDeck\setup.log');
end;

// Строку для PowerShell мы кладём в одинарные кавычки '...'. Внутри них особый символ — одинарная кавычка,
// она удваивается: O'Neil → O''Neil. Подвох: PowerShell считает одинарной кавычкой не только ASCII ',
// но и типографские ‘ ’ ‚ ‛ (U+2018–U+201B) — их тоже удваиваем, иначе путь с такой кавычкой оборвал бы
// строку и остаток стал бы командой. Так же делает C#-функция Quote в Program.cs.
// В Pascal '' внутри строки — одна кавычка, поэтому «одна кавычка» здесь — '''' , «две» — ''''''.
// #$2018 — символ по его коду (шестнадцатеричному).
function PsQuote(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '''', '''''', True);
  StringChangeEx(Result, #$2018, #$2018#$2018, True);
  StringChangeEx(Result, #$2019, #$2019#$2019, True);
  StringChangeEx(Result, #$201A, #$201A#$201A, True);
  StringChangeEx(Result, #$201B, #$201B#$201B, True);
  Result := '''' + Result + '''';
end;

function PowerShellExe: String;
begin
  // В 64-битном режиме {sys} — настоящая System32 (64-битный PowerShell).
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

// Запустить PowerShell с командой (скрыто, ждать конца). Вывод — в лог Inno. Возвращает код или -1.
function RunPowerShell(const Command: String): Integer;
var
  Code: Integer;
begin
  Result := -1;
  try
    if ExecAndLogOutput(PowerShellExe, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Command + '"',
                        '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code, nil) then
      Result := Code;
  except
    Log('PowerShell: ' + GetExceptionMessage);
  end;
end;

// ---------- Закрыть работающий SideDeck ----------

// Остановить сервер adb, запущенный из нашей папки ({app}\platform-tools\adb.exe). SideDeck при выходе его
// не гасит, а работающий adb.exe держит файл — Inno не смог бы его заменить или удалить.
// Заодно гасим adb старого SideDeck (0.5.0 и раньше работал из папки …\out\SideDeck или …\SideDeck из zip) —
// только если путь процесса кончается на «\SideDeck\platform-tools\adb.exe»: это точно наш adb, не чужой.
// Чужие adb (Android Studio и т. п. из других папок) не трогаем: фильтр по полному пути процесса.
procedure StopOurAdb(const AppDir: String);
begin
  RunPowerShell('Get-Process adb -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (' +
                '$_.Path.StartsWith(' + PsQuote(AddBackslash(AppDir)) + ', [StringComparison]::OrdinalIgnoreCase) -or ' +
                '$_.Path.EndsWith(''\SideDeck\platform-tools\adb.exe'', [StringComparison]::OrdinalIgnoreCase)) } | Stop-Process -Force');
end;

// Работает ли сейчас хоть один SideDeck.exe (в любом сеансе). Спрашиваем tasklist: фильтр по имени, вывод CSV
// без заголовка — если процесс есть, в выводе будет "SideDeck.exe". Ошибка запроса = «считаем, что жив»
// (тогда ниже просто сработает taskkill — это безопасно).
function SideDeckRunning: Boolean;
var
  Code, I: Integer;
  Output: TExecOutput;
begin
  Result := True;
  try
    if ExecAndCaptureOutput(ExpandConstant('{sys}\tasklist.exe'), '/FI "IMAGENAME eq SideDeck.exe" /FO CSV /NH', '',
                            SW_SHOWNORMAL, ewWaitUntilTerminated, Code, Output) and (Code = 0) then
    begin
      Result := False;
      for I := 0 to GetArrayLength(Output.StdOut) - 1 do
        if Pos('"sidedeck.exe"', Lowercase(Output.StdOut[I])) > 0 then Result := True;
    end;
  except
    Log('tasklist: ' + GetExceptionMessage);
  end;
end;

// Мягко закрыть SideDeck, затем (если не закрылся) — принудительно.
// ExitExe — какой SideDeck.exe запустить с «--exit». Неважно, из какой папки работает сам SideDeck:
// сигнал — общее именованное событие Windows (Local\SideDeck.Exit), его слышит любой экземпляр 0.6.0+.
procedure StopSideDeck(const ExitExe, AppDir: String);
var
  Code, I: Integer;
begin
  if FileExists(ExitExe) then
  begin
    // Коды --exit: 0 — сигнал отправлен (SideDeck сам ждёт до 5 с, пока программа закроется),
    // 1 — SideDeck не запущен (или это старая версия без --exit), 3 — нет прав (здесь не бывает: мы админ).
    if Exec(ExitExe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    begin
      Log(Format('SideDeck --exit: код %d', [Code]));
      // Сигнал принят: даём ещё до 2 с закончить выход (отключить виртуальный монитор и т. п.).
      if Code = 0 then
        for I := 1 to 8 do
          if SideDeckRunning then Sleep(250);
    end
    else
      Log('SideDeck --exit: не запустился: ' + SysErrorMessage(Code));
  end;
  // Добиваем только то, что ещё живо: старая версия (0.5.0 и раньше не знает --exit) или программа не успела
  // закрыться. /F — принудительно, /IM — по имени файла.
  if SideDeckRunning then
  begin
    if Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM SideDeck.exe', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Log(Format('taskkill SideDeck.exe: код %d', [Code]));
    // Дать Windows отпустить файлы завершённого процесса.
    Sleep(500);
  end
  else
    Log('SideDeck не запущен (или закрылся сам) — taskkill не нужен');
  StopOurAdb(AppDir);
end;

// Событие Inno: вызывается на шаге «Подготовка к установке», до копирования файлов.
// Вернуть пустую строку = продолжать.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  TmpExe: String;
begin
  Result := '';
  WizardForm.PreparingLabel.Caption := CustomMessage('StatusClosing');
  // Для «--exit» берём НОВЫЙ SideDeck.exe из самого установщика (распаковка во {tmp}), а не тот, что
  // стоит на диске: старый (0.5.0 и раньше, в том числе из out\SideDeck, куда смотрит старая задача
  // Планировщика) не знает «--exit» и просто запустился бы ещё раз. Событие выхода общее, так что новый exe
  // закрывает SideDeck, где бы тот ни работал; старые версии добивает taskkill.
  TmpExe := '';
  try
    ExtractTemporaryFile('SideDeck.exe');
    TmpExe := ExpandConstant('{tmp}\SideDeck.exe');
  except
    Log('Не удалось распаковать SideDeck.exe во временную папку: ' + GetExceptionMessage);
  end;
  StopSideDeck(TmpExe, ExpandConstant('{app}'));
end;

// ---------- Исходный пользователь (для автозапуска) ----------

// Похоже ли на SID учётной записи пользователя и безопасно ли передавать в командную строку:
// ровно «S-1-5-21-ч-ч-ч-ч» (ч — непустое число: три числа компьютера/домена и номер пользователя), длина до 184.
// Встроенные (S-1-5-18 — SYSTEM) и группы (S-1-5-32-…) не подходят — так же строго проверяет и SideDeck (IsValidSidText).
// Любой другой символ (пробел, кавычка, буква, перевод строки) — отказ: файл с SID мог подменить кто угодно.
function IsSafeSid(const S: String): Boolean;
var
  I, Parts: Integer;
begin
  Result := False;
  if (Length(S) < 16) or (Length(S) > 184) then Exit;   // самый короткий — «S-1-5-21-1-2-3-4» (16 символов)
  if Copy(S, 1, 9) <> 'S-1-5-21-' then Exit;
  Parts := 1;                                // после «S-1-5-21-» начинается первое число
  for I := 10 to Length(S) do
  begin
    if S[I] = '-' then
    begin
      if S[I - 1] = '-' then Exit;          // пустое число (два дефиса подряд)
      Parts := Parts + 1;
    end
    else if (S[I] < '0') or (S[I] > '9') then Exit;
  end;
  Result := (S[Length(S)] <> '-') and (Parts = 4);
end;

// SID пользователя, который запустил Setup.exe, — для задачи автозапуска («--sid S-1-5-21-…»).
// Почему так сложно: установщик работает с правами админа, и если при запросе UAC ввели другой аккаунт, то
// «текущий пользователь» установщика — этот админ. А автозапуск нужен тому, кто сидит за компьютером.
// ExecAsOriginalUser запускает процесс от имени того, кто запустил Setup.exe; PowerShell пишет его SID в файл.
// Почему SID, а не имя «ДОМЕН\имя»: LoadStringsFromFile читает файл в кодировке ANSI, и кириллическое имя
// («ПК\Иван») превратилось бы в «кракозябры» — задача не создалась бы. В SID только латиница, цифры и дефисы
// (ASCII), его не испортит никакая кодировка; имя по SID SideDeck узнаёт сам у Windows.
// Куда писать файл: во {tmp} нельзя — у повышенного Setup эта папка закрыта для обычного пользователя (только
// чтение, справка Inno «Temporary directory security»). Поэтому C:\ProgramData: там любой пользователь может
// создать файл (права Windows по умолчанию). Раз создать файл там может кто угодно, имя делаем непредсказуемым
// (SHA-256 от времени до миллисекунд, двух случайных чисел и имени нашей случайной папки {tmp}), заранее
// существующий файл не используем, прочитанное строго проверяем (IsSafeSid), файл сразу удаляем.
// Ограничение Inno: если Setup.exe запустили через «Запуск от имени администратора» (или из уже повышенного окна),
// «исходный» пользователь — это уже админ, и ExecAsOriginalUser работает от его имени: автозапуск будет для
// админа. Обхода нет (то же ограничение описано в справке к флагу runasoriginaluser).
function GetOriginalUserSid: String;
var
  FileName: String;
  Code: Integer;
  Lines: TArrayOfString;
begin
  Result := '';
  FileName := ExpandConstant('{commonappdata}\SideDeck-setup-user-') +
    Copy(GetSHA256OfString(GetDateTimeString('yyyymmddhhnnsszzz', #0, #0) + IntToStr(Random(2147483647)) +
                           IntToStr(Random(2147483647)) + ExpandConstant('{tmp}')), 1, 32) + '.txt';
  if FileExists(FileName) then
  begin
    Log('Файл для SID пользователя уже существует (подложен?) — --sid не передаём: ' + FileName);
    Exit;
  end;
  try
    // .User.Value — SID вида S-1-5-21-…; WriteAllText без кодировки пишет UTF-8 без BOM, а для ASCII-символов
    // это ровно те же байты, что и ANSI, — поэтому LoadStringsFromFile прочитает SID без искажений.
    ExecAsOriginalUser(PowerShellExe, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
      '[IO.File]::WriteAllText(' + PsQuote(FileName) + ', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value)"',
      '', SW_HIDE, ewWaitUntilTerminated, Code);
  except
    Log('ExecAsOriginalUser: ' + GetExceptionMessage);
  end;
  if LoadStringsFromFile(FileName, Lines) and (GetArrayLength(Lines) > 0) then
    Result := Trim(Lines[0]);
  DeleteFile(FileName);
  // Не похоже на SID — лучше не передавать --sid вовсе (SideDeck возьмёт пользователя установщика).
  if not IsSafeSid(Result) then
  begin
    Log('Не удалось узнать SID исходного пользователя (получено ' + IntToStr(Length(Result)) +
        ' символов, не «S-1-…») — --sid не передаём, автозапуск будет для пользователя установщика');
    Result := '';
  end
  else
    Log('SID исходного пользователя: ' + Result);
end;

// ---------- Команды «SideDeck.exe --setup …» ----------

// Текст причины для окна ошибки: программа отработала с кодом → «код N»; не запустилась вовсе → Code — это
// код ошибки Windows, его понятное описание даёт SysErrorMessage (например, «Не удаётся найти указанный файл»).
function FailureText(const Started: Boolean; const Code: Integer): String;
begin
  if Started then
    Result := FmtMessage(CustomMessage('ExitCodeText'), [IntToStr(Code)])
  else
    Result := SysErrorMessage(Code);
end;

// Запустить одно действие. Возвращает True при успехе (0 или 3010). При ошибке показывает окно с подсказкой
// (в тихой установке /SUPPRESSMSGBOXES окно пропускается) — установка всё равно продолжается.
function RunSetupAction(const Action, ExtraParams, StatusMsg, StepName, Hint: String): Boolean;
var
  Code: Integer;
  Started: Boolean;
begin
  WizardForm.StatusLabel.Caption := CustomMessage(StatusMsg);
  Code := -1;
  Started := False;
  try
    // ExecAndLogOutput — как Exec, но вывод программы попадает в лог Inno (SideDeck печатает туда то же, что в setup.log).
    Started := ExecAndLogOutput(ExpandConstant('{app}\SideDeck.exe'), '--setup ' + Action + ExtraParams,
                                ExpandConstant('{app}'), SW_SHOWNORMAL, ewWaitUntilTerminated, Code, nil);
  except
    Log('--setup ' + Action + ': ' + GetExceptionMessage);
  end;
  if not Started then
    Log(Format('--setup %s: не запустился (%d)', [Action, Code]))
  else
    Log(Format('--setup %s: код %d', [Action, Code]));
  if Started and (Code = CodeRebootRequired) then RebootNeeded := True;
  Result := Started and ((Code = 0) or (Code = CodeRebootRequired));
  if not Result then
    SuppressibleMsgBox(FmtMessage(CustomMessage('ActionFailed'), [
      CustomMessage(StepName), FailureText(Started, Code), CustomMessage(Hint), SetupLogPath]), mbError, MB_OK, IDOK);
end;

// То же для «выключающих» действий (галочка снята): ошибку только пишем в лог, окно не показываем —
// человек ничего не просил включать.
procedure RunQuietAction(const Action: String);
var
  Code: Integer;
begin
  try
    if ExecAndLogOutput(ExpandConstant('{app}\SideDeck.exe'), '--setup ' + Action, ExpandConstant('{app}'),
                        SW_SHOWNORMAL, ewWaitUntilTerminated, Code, nil) then
      Log(Format('--setup %s: код %d', [Action, Code]));
  except
    Log('--setup ' + Action + ': ' + GetExceptionMessage);
  end;
end;

// Событие Inno: смена шага установки. ssPostInstall — файлы уже скопированы.
procedure CurStepChanged(CurStep: TSetupStep);
var
  User, UserParam: String;
begin
  if CurStep <> ssPostInstall then Exit;

  // 1) Брандмауэр: галочка «Доступ по Wi-Fi» управляет только правилом (config.json не трогаем).
  //    Снята — правило убираем (если было от прошлой установки): «снято = правила нет».
  if WizardIsTaskSelected('wifi') then
    RunSetupAction('firewall-add', '', 'StatusFirewall', 'NameFirewall', 'HintFirewall')
  else
    RunQuietAction('firewall-remove');

  // 2) Автозапуск — задача Планировщика «SideDeck» на вход исходного пользователя, путь — к новому exe.
  //    Старую задачу (например, на out\SideDeck) команда перезаписывает. Снята галочка — задачу удаляем.
  AutostartOk := False;
  if WizardIsTaskSelected('autostart') then
  begin
    User := GetOriginalUserSid;
    UserParam := '';
    // В SID нет пробелов и кавычек (это проверил IsSafeSid), поэтому кавычки вокруг него не нужны.
    if User <> '' then UserParam := ' --sid ' + User;
    AutostartOk := RunSetupAction('autostart-on', UserParam, 'StatusAutostart', 'NameAutostart', 'HintAutostart');
  end
  else
    RunQuietAction('autostart-off');

  // 3) Драйверы. Если уже стоят — команды сами это видят и ничего не меняют. Снятая галочка = ничего не делаем
  //    (чужие драйверы не трогаем никогда).
  if WizardIsTaskSelected('vdd') then
    RunSetupAction('vdd-install', '', 'StatusVdd', 'NameVdd', 'HintVdd');
  if WizardIsTaskSelected('pawnio') then
    RunSetupAction('pawnio-install', '', 'StatusPawnio', 'NamePawnio', 'HintPawnio');
end;

// Для [Run]: какую из двух строк «Запустить SideDeck» показать.
function AutostartReady: Boolean;
begin
  Result := AutostartOk;
end;

// Для [Run], строка 3: тихая установка и автозапуск создан — перезапустить SideDeck через задачу Планировщика.
// WizardSilent — встроенная функция Inno: True при /SILENT и /VERYSILENT.
function SilentRestartNeeded: Boolean;
begin
  Result := WizardSilent and AutostartOk;
end;

// Событие Inno: нужна ли перезагрузка в конце (кто-то из драйверов вернул 3010).
function NeedRestart: Boolean;
begin
  Result := RebootNeeded;
end;

// Последнее окно: без автозапуска дописываем строку про права администратора.
// Текст надписи стал выше → сдвигаем вниз то, что под ней (галочка «Запустить», выбор «перезагрузить»).
procedure CurPageChanged(CurPageID: Integer);
var
  OldHeight, Delta: Integer;
begin
  if (CurPageID <> wpFinished) or AutostartOk then Exit;
  OldHeight := WizardForm.FinishedLabel.Height;
  WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + CustomMessage('NoAutostartNote');
  WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
  Delta := WizardForm.FinishedLabel.Height - OldHeight;
  if Delta > 0 then
  begin
    WizardForm.RunList.Top := WizardForm.RunList.Top + Delta;
    WizardForm.YesRadio.Top := WizardForm.YesRadio.Top + Delta;
    WizardForm.NoRadio.Top := WizardForm.NoRadio.Top + Delta;
  end;
end;

// ---------- Удаление ----------

// Запуск команды при удалении. Ошибку показываем: «после удаления осталась задача/правило» — то, чего быть не должно.
function RunUninstallAction(const Action, StepName: String): Integer;
var
  Code: Integer;
  Started: Boolean;
begin
  Result := -1;
  Code := -1;
  Started := False;
  try
    Started := ExecAndLogOutput(ExpandConstant('{app}\SideDeck.exe'), '--setup ' + Action, ExpandConstant('{app}'),
                                SW_SHOWNORMAL, ewWaitUntilTerminated, Code, nil);
  except
    Log('--setup ' + Action + ': ' + GetExceptionMessage);
  end;
  if Started then Result := Code;
  Log(Format('--setup %s: запущен=%d, код %d', [Action, Ord(Started), Code]));
  if Result = CodeRebootRequired then UninstallRebootNeeded := True;
  if (Result <> 0) and (Result <> CodeRebootRequired) and (StepName <> '') then
    SuppressibleMsgBox(FmtMessage(CustomMessage('UninstallStepFailed'), [
      CustomMessage(StepName), FailureText(Started, Code), SetupLogPath]), mbError, MB_OK, IDOK);
end;

// Запасной путь удаления, когда {app}\SideDeck.exe уже нет (удалили руками, сбой): убираем то же самое
// стандартными средствами Windows. Имена — те же, что в Firewall.cs и Autostart (Program.cs).
// Ошибки только в лог: если задачи/правила нет, команды вернут ошибку — это нормально.
procedure RunLogged(const Exe, Params: String);
var
  Code: Integer;
begin
  if Exec(ExpandConstant('{sys}\') + Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log(Format('%s %s: код %d', [Exe, Params, Code]))
  else
    Log(Format('%s %s: не запустился: %s', [Exe, Params, SysErrorMessage(Code)]));
end;

procedure FallbackCleanup;
begin
  Log('SideDeck.exe нет — убираем задачу и правила напрямую (schtasks, netsh)');
  RunLogged('taskkill.exe', '/F /IM SideDeck.exe');
  // /Delete /TN SideDeck /F — удалить задачу Планировщика «SideDeck» без вопроса.
  RunLogged('schtasks.exe', '/Delete /TN "SideDeck" /F');
  // netsh advfirewall firewall delete rule name="…" — удалить правило брандмауэра по имени.
  RunLogged('netsh.exe', 'advfirewall firewall delete rule name="SideDeck (TCP 47800)"');
  RunLogged('netsh.exe', 'advfirewall firewall delete rule name="SideDeck (UDP 47801)"');
  RunLogged('netsh.exe', 'advfirewall firewall delete rule name="SideDeck (TCP 47802)"');
  // Плюс правила, которые Windows создала сама для SideDeck.exe (окно «Разрешить доступ?» при первом запуске):
  // name=all program="…" — все правила с этим путём программы, как бы они ни назывались (см. Firewall.RemoveArgs).
  RunLogged('netsh.exe', 'advfirewall firewall delete rule name=all program="' + ExpandConstant('{app}\SideDeck.exe') + '"');
  StopOurAdb(ExpandConstant('{app}'));
end;

// Событие удаления. usUninstall — ДО удаления файлов: SideDeck.exe ещё на месте, его команды можно звать.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Exe: String;
  Marker: Cardinal;
begin
  if CurUninstallStep <> usUninstall then Exit;
  Exe := ExpandConstant('{app}\SideDeck.exe');
  if not FileExists(Exe) then
  begin
    FallbackCleanup;
    Exit;
  end;

  // 1) Закрыть SideDeck (и наш adb), иначе файлы заняты и останутся в Program Files.
  StopSideDeck(Exe, ExpandConstant('{app}'));

  // 2) Убрать задачу автозапуска и правила брандмауэра. Обе команды можно звать, даже если ничего нет.
  RunUninstallAction('autostart-off', 'NameAutostartOff');
  RunUninstallAction('firewall-remove', 'NameFirewallOff');

  // 3) Драйвер виртуального монитора — только если его ставил SideDeck (метка InstalledVdd = 1 в
  //    HKLM\Software\SideDeck, 64-битная часть реестра) и только после вопроса. По умолчанию «Нет»
  //    (и в тихом удалении тоже): мониторы могли быть настроены и для других программ.
  //    PawnIO не удаляем никогда: им пользуются другие программы (LibreHardwareMonitor, FanControl).
  if RegQueryDWordValue(HKLM64, 'Software\SideDeck', 'InstalledVdd', Marker) and (Marker = 1) then
    if SuppressibleMsgBox(CustomMessage('AskRemoveVdd'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      RunUninstallAction('vdd-uninstall', 'NameVdd');
end;

function UninstallNeedRestart: Boolean;
begin
  Result := UninstallRebootNeeded;
end;
