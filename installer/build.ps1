# ============================================================================
# SideDeck — полная сборка релиза: программа для ПК, APK, установщик и zip.
# ============================================================================
# Запуск (из любой папки, в PowerShell):
#   powershell -ExecutionPolicy Bypass -File .\installer\build.ps1
#   ... -Force   — пересобрать, даже если папка release\SideDeck-<версия> уже есть (старый комплект заменяется после проверок)
#
# Что делает по шагам:
#   1) берёт версию из pc\SideDeck.Pc\SideDeck.Pc.csproj и versionCode из android\app\build.gradle.kts;
#   2) dotnet publish → build\stage\SideDeck (НЕ out\SideDeck: тот exe занят, пока работает ваш SideDeck);
#   3) gradlew assembleRelease → APK (подписан вашим ключом из android\keystore.properties — сам скрипт
#      этот файл не читает), копия в build\stage\SideDeck\android\SideDeck.apk + SideDeck.apk.version;
#   4) лицензии → build\stage\SideDeck\Лицензии;
#   5) Inno Setup (ISCC.exe) → временный SideDeck-<версия>-Setup.exe; затем поиск личных данных (Find-PersonalData)
#      в папке сборки, распакованном APK и Setup.exe — нашлось хоть что-то → сборка останавливается;
#   6) папка release\SideDeck-<версия> (Windows, Android, Лицензии, Установка.txt) и zip рядом;
#   7) освобождает память: останавливает демоны сборки Gradle и dotnet.
# Ничего не устанавливает и систему не меняет — только файлы в build\ и release\.
#
# Файл сохранён в UTF-8 с BOM: без BOM Windows PowerShell 5.1 читает русские буквы неправильно.
# ============================================================================

param(
    [switch]$Force   # [switch] — флаг без значения: есть в командной строке = $true
)

# Любая ошибка команды PowerShell сразу останавливает скрипт (а не тихо идёт дальше).
$ErrorActionPreference = 'Stop'

# $PSScriptRoot — папка, где лежит этот скрипт (installer\); корень проекта — на уровень выше.
$Root     = Split-Path -Parent $PSScriptRoot
$StageTop = Join-Path $Root 'build\stage'
$Stage    = Join-Path $StageTop 'SideDeck'
$Release  = Join-Path $Root 'release'
$Iscc     = Join-Path $Root 'tools\innosetup\ISCC.exe'

# Внешние программы (dotnet, gradlew, ISCC) об ошибке сообщают кодом возврата в $LASTEXITCODE,
# а не исключением. Этот помощник проверяет код и останавливает сборку с понятным текстом.
function Assert-ExitCode([string]$What) {
    if ($LASTEXITCODE -ne 0) { throw "$What завершился с кодом $LASTEXITCODE" }
}

function Write-Step([string]$Text) {
    Write-Host ''
    Write-Host "=== $Text ===" -ForegroundColor Cyan
}

# Проверка, что путь лежит внутри папки проекта — защита перед удалением (чтобы ошибка в пути
# никогда не снесла что-то чужое).
function Assert-InsideRoot([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (-not $full.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Отказ: путь $full вне папки проекта $Root"
    }
}

# Поиск личных данных в готовых файлах (имя, ник, серийник телефона, IP серверов, путь C:\Users\…).
# Образцы: «C:\Users\» здесь + личные строки из installer\personal-data.local.txt (файл в .gitignore: сами личные
# данные не должны попасть в git вместе со скриптом). Файла нет (сборка на чужом ПК) — проверяем только «C:\Users\».
# Каждый образец ищем в трёх видах байтов: UTF-8 (для латиницы это и есть ASCII), UTF-16LE (так строки хранятся
# внутри .NET и Windows-программ) и Windows-1251 (старые программы с русским текстом); латиницу — ещё в нижнем
# и верхнем регистре. Возвращает список строк «файл: что найдено».
function Find-PersonalData($Files) {
    $patterns = [Collections.Generic.List[string]]::new()
    $patterns.Add('C:\Users\')
    $local = Join-Path $PSScriptRoot 'personal-data.local.txt'
    if (Test-Path $local) {
        Get-Content -Encoding UTF8 $local | ForEach-Object { $_.Trim() } |
            Where-Object { $_ -and -not $_.StartsWith('#') } | ForEach-Object { $patterns.Add($_) }
    }
    else { Write-Warning "Нет $local — ищу только «C:\Users\» (личные строки владельца не проверяются)" }

    # Latin1 (ISO-8859-1) переводит каждый байт ровно в один символ с тем же кодом — так поиск байтов
    # превращается в быстрый поиск подстроки (string.IndexOf), а не в медленный цикл PowerShell.
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    # Windows PowerShell 5.1 знает 1251 сам; PowerShell 7 — только после регистрации провайдера кодовых страниц.
    try { [Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance) } catch { }
    $cp1251 = try { [Text.Encoding]::GetEncoding(1251) } catch { $null }
    $needles = [Collections.Generic.List[object]]::new()
    foreach ($p in $patterns) {
        $variants = @($p)
        if ($p -cmatch '^[\x20-\x7E]+$') { $variants += $p.ToLowerInvariant(); $variants += $p.ToUpperInvariant() }
        foreach ($v in ($variants | Select-Object -Unique)) {
            $encs = @([Text.Encoding]::UTF8, [Text.Encoding]::Unicode)
            if ($cp1251 -and $v -match '[^\x00-\x7F]') { $encs += $cp1251 }
            foreach ($e in $encs) {
                $needles.Add([pscustomobject]@{ Text = $p; Enc = $e.WebName; Key = $latin1.GetString($e.GetBytes($v)) })
            }
        }
    }
    $hits = [Collections.Generic.List[string]]::new()
    foreach ($f in $Files) {
        $data = $latin1.GetString([IO.File]::ReadAllBytes($f.FullName))
        foreach ($n in $needles) {
            if ($data.IndexOf($n.Key, [StringComparison]::Ordinal) -ge 0) { $hits.Add("$($f.FullName): «$($n.Text)» ($($n.Enc))") }
        }
        $data = $null
    }
    return ,$hits
}

# All callers hold the build lock. Use exact, non-overwriting renames for both
# files and directories so a failed move cannot merge two release folders.
function Move-ReleaseArtifact($From, $To) {
    if ([IO.Directory]::Exists($From)) { [IO.Directory]::Move($From, $To) }
    else { [IO.File]::Move($From, $To) }
}

function Publish-Release($Pending, $Destination, $Names, [switch]$Replace) {
    $backup = Join-Path $Pending 'previous'
    $saved = [Collections.Generic.List[string]]::new()
    $installed = [Collections.Generic.List[string]]::new()
    foreach ($name in $Names) {
        if (-not (Test-Path -LiteralPath (Join-Path $Pending $name))) { throw "Missing candidate: $name" }
        if (-not $Replace -and (Test-Path -LiteralPath (Join-Path $Destination $name))) {
            throw "Already published: $name (use -Force)"
        }
    }
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    [IO.Directory]::CreateDirectory($backup) | Out-Null
    try {
        foreach ($name in $Names) {
            $target = Join-Path $Destination $name
            if ($Replace -and (Test-Path -LiteralPath $target)) {
                Move-ReleaseArtifact $target (Join-Path $backup $name)
                $saved.Add($name)
            }
            Move-ReleaseArtifact (Join-Path $Pending $name) $target
            $installed.Add($name)
        }
    }
    catch {
        $failure = $_
        $errors = @()
        $installed.Reverse()
        foreach ($name in $installed) {
            try { Move-ReleaseArtifact (Join-Path $Destination $name) (Join-Path $Pending $name) }
            catch { $errors += $_.Exception.Message }
        }
        foreach ($name in $saved) {
            try { Move-ReleaseArtifact (Join-Path $backup $name) (Join-Path $Destination $name) }
            catch { $errors += $_.Exception.Message }
        }
        if ($errors) { throw "Publication failed: $failure. Recovery files: $Pending. $($errors -join ', ')" }
        throw $failure
    }
}

$pending = $null
$buildLock = $null
$committed = $false
Push-Location $Root
try {
    # ---------- 1. Версии ----------
    Write-Step 'Версии'
    # [xml] — разобрать текст как XML; дальше к тегам можно обращаться через точку.
    [xml]$csproj = Get-Content -Raw -Encoding UTF8 'pc\SideDeck.Pc\SideDeck.Pc.csproj'
    $Version = @($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    if (-not $Version) { throw 'В csproj нет <Version>' }

    $gradle = Get-Content -Raw -Encoding UTF8 'android\app\build.gradle.kts'
    # -match ищет по регулярному выражению; найденные группы ( ) попадают в $Matches[1], [2]…
    if ($gradle -notmatch 'versionCode\s*=\s*(\d+)') { throw 'В build.gradle.kts нет versionCode' }
    $VersionCode = $Matches[1]
    if ($gradle -notmatch 'versionName\s*=\s*"([^"]+)"') { throw 'В build.gradle.kts нет versionName' }
    if ($Matches[1] -ne $Version) {
        throw "Версии не совпадают: csproj $Version, а build.gradle.kts versionName $($Matches[1])"
    }
    Write-Host "Версия $Version, versionCode APK $VersionCode"

    if ($Version -notmatch '^[0-9]+(?:[.][0-9A-Za-z-]+)*(?:[-+][0-9A-Za-z.-]+)?$') { throw "Invalid version: $Version" }
    $build = Join-Path $Root 'build'
    [IO.Directory]::CreateDirectory($build) | Out-Null
    # Keep the lock file between runs. The OS releases its handle on process exit.
    $buildLock = [IO.File]::Open((Join-Path $build 'release.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    $names = @("SideDeck-$Version", "SideDeck-$Version.zip", "SideDeck-$Version-Setup.exe")
    foreach ($name in $names) {
        if (-not $Force -and (Test-Path -LiteralPath (Join-Path $Release $name))) { throw "Already published: $name (use -Force)" }
    }
    $pending = Join-Path $build ("release-" + [guid]::NewGuid())
    New-Item -ItemType Directory $pending | Out-Null
    $RelDir = Join-Path $pending $names[0]
    $RelZip = Join-Path $pending $names[1]
    $SetupExe = Join-Path $pending $names[2]

    # ---------- 2. Программа для ПК ----------
    Write-Step 'dotnet publish → build\stage\SideDeck'
    # Чистая папка сборки каждый раз: старые файлы не должны попасть в установщик.
    if (Test-Path $StageTop) { Assert-InsideRoot $StageTop; Remove-Item -Recurse -Force $StageTop }
    # Команда из docs\STATUS.md, только папка вывода другая. Ключи:
    #   -c Release -r win-x64 --self-contained — релиз для 64-битной Windows вместе с .NET (ставить .NET не нужно);
    #   PublishSingleFile — один SideDeck.exe (управляемый код .NET внутри него);
    #   IncludeNativeLibrariesForSelfExtract=false — нативные dll НЕ внутри exe, а отдельными файлами рядом.
    #     Почему: «внутри» значит, что при каждом запуске .NET распаковывает их в %TEMP%\.net\SideDeck\… — папку
    #     обычного пользователя, и берёт уже распакованные. SideDeck работает с правами админа (задача Планировщика),
    #     а пользователь (или вирус с его правами) мог бы заранее подложить туда свою dll — она загрузилась бы от админа.
    #     Рядом с exe в Program Files файлы меняет только администратор;
    #   DebugType=none — без .pdb. adb и драйверы кладёт рядом сам csproj (ExcludeFromSingleFile).
    & dotnet publish pc/SideDeck.Pc -c Release -r win-x64 --self-contained -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=none -o $Stage
    Assert-ExitCode 'dotnet publish'

    # Всё ли на месте: без этих файлов установщик бы собрался, но не работал.
    $need = @(
        'SideDeck.exe',
        # нативные библиотеки рядом с exe (см. выше): ASP.NET Core, Mono.Posix (LibreHardwareMonitor), TraceEvent (FPS)
        'aspnetcorev2_inprocess.dll', 'MonoPosixHelper.dll', 'libMonoPosixHelper.dll',
        'amd64\KernelTraceControl.dll', 'amd64\msdia140.dll',
        'platform-tools\adb.exe', 'platform-tools\AdbWinApi.dll', 'platform-tools\AdbWinUsbApi.dll', 'platform-tools\NOTICE.txt',
        'drivers\vdd\MttVDD.inf', 'drivers\vdd\MttVDD.dll', 'drivers\vdd\mttvdd.cat',
        'drivers\pawnio\PawnIO_setup.exe'
    )
    foreach ($f in $need) {
        if (-not (Test-Path (Join-Path $Stage $f))) { throw "После publish нет $f (лежат ли файлы в tools\?)" }
    }
    # И наоборот: в корне папки сборки не должно быть файлов, которых не знают установщик и zip
    # (новая зависимость с нативной dll иначе тихо потерялась бы: .iss берёт *.dll, но лучше знать заранее).
    $known = @('SideDeck.exe', 'aspnetcorev2_inprocess.dll', 'MonoPosixHelper.dll', 'libMonoPosixHelper.dll')
    $extra = @(Get-ChildItem -File $Stage | Where-Object { $known -notcontains $_.Name } | ForEach-Object Name)
    if ($extra.Count -gt 0) { throw "После publish в $Stage неизвестные файлы: $($extra -join ', ') — добавьте их в build.ps1 и SideDeck.iss" }
    $knownDirs = @('platform-tools', 'drivers', 'amd64')
    $extraDirs = @(Get-ChildItem -Directory $Stage | Where-Object { $knownDirs -notcontains $_.Name } | ForEach-Object Name)
    if ($extraDirs.Count -gt 0) { throw "После publish в $Stage неизвестные папки: $($extraDirs -join ', ') — добавьте их в build.ps1 и SideDeck.iss" }

    # Проверка запуска: exe без распаковки dll должен стартовать. «--setup nope» — неизвестное действие:
    # SideDeck ничего не меняет и отвечает кодом 2 (если exe не стартует, код будет другим).
    # Start-Process -Wait дожидается конца, -PassThru возвращает объект процесса с ExitCode; -WindowStyle Hidden — без окна.
    $probe = Start-Process -FilePath (Join-Path $Stage 'SideDeck.exe') -ArgumentList '--setup', 'nope' -Wait -PassThru -WindowStyle Hidden
    if ($probe.ExitCode -ne 2) { throw "Проверка запуска: SideDeck.exe --setup nope вернул $($probe.ExitCode), ожидался 2" }
    Write-Host 'Проверка запуска SideDeck.exe --setup nope: код 2 — OK'

    # ---------- 3. APK ----------
    Write-Step 'gradlew assembleRelease'
    # Переменные окружения для Gradle: JDK из Android Studio и Android SDK. $env:… меняет их только для
    # этого окна PowerShell и запущенных из него программ, не для всей системы.
    $env:JAVA_HOME    = 'C:\Program Files\Android\Android Studio\jbr'
    $env:ANDROID_HOME = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
    # Test-Path — есть ли папка. Без JDK или SDK Gradle упал бы с длинной непонятной ошибкой — лучше сразу сказать.
    if (-not (Test-Path (Join-Path $env:JAVA_HOME 'bin\java.exe'))) {
        throw "Нет JDK: $env:JAVA_HOME\bin\java.exe. Установите Android Studio (JDK лежит в её папке jbr) или поправьте путь в build.ps1"
    }
    if (-not (Test-Path $env:ANDROID_HOME)) {
        throw "Нет Android SDK: $env:ANDROID_HOME. Откройте Android Studio → SDK Manager и установите SDK"
    }
    Push-Location (Join-Path $Root 'android')
    try {
        & .\gradlew.bat assembleRelease
        Assert-ExitCode 'gradlew assembleRelease'
    }
    finally {
        # Демон Gradle держит ~2 ГБ памяти после сборки — останавливаем в любом случае (даже после ошибки).
        & .\gradlew.bat --stop | Out-Host
        Pop-Location
    }
    $apkSrc = Join-Path $Root 'android\app\build\outputs\apk\release\app-release.apk'
    if (-not (Test-Path $apkSrc)) { throw "Нет $apkSrc" }
    $apkDir = Join-Path $Stage 'android'
    New-Item -ItemType Directory -Force $apkDir | Out-Null
    Copy-Item $apkSrc (Join-Path $apkDir 'SideDeck.apk')
    # Рядом — одно число versionCode без перевода строки: по нему SideDeck решает, обновлять ли телефон.
    Set-Content -Path (Join-Path $apkDir 'SideDeck.apk.version') -Value $VersionCode -NoNewline -Encoding Ascii

    # ---------- 4. Лицензии ----------
    Write-Step 'Лицензии'
    $lic = Join-Path $Stage 'Лицензии'
    New-Item -ItemType Directory -Force $lic | Out-Null
    Copy-Item (Join-Path $Root 'LICENSE')                       (Join-Path $lic 'SideDeck-MIT.txt')
    Copy-Item (Join-Path $Root 'android\licenses\Manrope-OFL.txt') (Join-Path $lic 'Manrope-OFL.txt')
    Copy-Item (Join-Path $Stage 'platform-tools\NOTICE.txt')    (Join-Path $lic 'Android-platform-tools-NOTICE.txt')
    Copy-Item (Join-Path $PSScriptRoot 'Лицензии\*')            $lic   # полные тексты: MIT/Apache-2.0/MPL-2.0/GPL-2.0, уведомления .NET
    # Текстовые файлы с {VERSION} — подставляем версию. -Encoding UTF8 в PowerShell 5.1 пишет UTF-8 с BOM
    # (Блокнот и любые программы откроют русский текст правильно).
    $third = (Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'Сторонние компоненты.txt')).Replace('{VERSION}', $Version)
    Set-Content -Path (Join-Path $lic 'Сторонние компоненты.txt') -Value $third -NoNewline -Encoding UTF8
    Copy-Item (Join-Path $PSScriptRoot 'Лицензии-добавка.txt') (Join-Path $lic 'Драйверы и установщик.txt')

    # ---------- 5. Установщик ----------
    Write-Step 'Inno Setup → временный SideDeck-<версия>-Setup.exe'
    # /Dимя=значение — задать переменную препроцессора Inno (в .iss это {#имя}).
    $isccOut = & $Iscc "/DAppVersion=$Version" "/DStageDir=$Stage" "/DOutputDir=$pending" (Join-Path $PSScriptRoot 'SideDeck.iss')
    $isccCode = $LASTEXITCODE
    $isccOut | Out-Host
    if ($isccCode -ne 0) { throw "ISCC завершился с кодом $isccCode" }
    # Предупреждения компилятор печатает строками «Warning: …», но сборку не останавливает — останавливаем сами:
    # в чистом скрипте их быть не должно (предупреждение часто значит реальную ошибку в .iss).
    $warn = @($isccOut | Where-Object { $_ -match '^\s*Warning\b' })
    if ($warn.Count -gt 0) { throw "ISCC: предупреждений — $($warn.Count), сборка остановлена:`n$($warn -join "`n")" }
    if (-not (Test-Path $SetupExe)) { throw "Нет $SetupExe" }

    # ---------- 5б. Поиск личных данных ----------
    Write-Step 'Поиск личных данных (папка сборки, распакованный APK, Setup.exe)'
    # APK — это zip: распаковываем во временную папку build\scan-apk, чтобы искать внутри (в classes.dex и ресурсах).
    $apkScan = Join-Path $Root 'build\scan-apk'
    if (Test-Path $apkScan) { Assert-InsideRoot $apkScan; Remove-Item -Recurse -Force $apkScan }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $Stage 'android\SideDeck.apk'), $apkScan)
    $files = @(Get-ChildItem -File -Recurse $Stage) + @(Get-ChildItem -File -Recurse $apkScan) + @(Get-Item $SetupExe)
    $hits = Find-PersonalData $files
    Remove-Item -Recurse -Force $apkScan
    if ($hits.Count -gt 0) { throw "Найдены личные данные — сборка остановлена:`n$($hits -join "`n")" }
    Write-Host "Проверено файлов: $($files.Count) — личных данных нет"

    # ---------- 6. Папка релиза и zip ----------
    Write-Step "release\SideDeck-$Version и zip"
    # Раскладка как в прошлых релизах + drivers\ рядом с exe (для пунктов трея «Установить драйвер …»).
    $win = Join-Path $RelDir 'Windows'
    New-Item -ItemType Directory -Force $win | Out-Null
    Copy-Item (Join-Path $Stage 'SideDeck.exe') $win
    # Нативные dll и папка amd64 — рядом с exe (без них FPS/датчики не загрузятся; см. шаг 2).
    Copy-Item (Join-Path $Stage '*.dll') $win
    Copy-Item (Join-Path $Stage 'amd64') $win -Recurse
    Copy-Item (Join-Path $Stage 'platform-tools') $win -Recurse
    Copy-Item (Join-Path $Stage 'drivers') $win -Recurse
    # APK для zip лежит в Android\; в Windows\android\ его тоже кладём — тогда SideDeck из zip сам обновит телефон.
    Copy-Item (Join-Path $Stage 'android') $win -Recurse
    $andr = Join-Path $RelDir 'Android'
    New-Item -ItemType Directory -Force $andr | Out-Null
    Copy-Item (Join-Path $Stage 'android\SideDeck.apk') (Join-Path $andr "SideDeck-$Version.apk")
    Copy-Item $lic (Join-Path $RelDir 'Лицензии') -Recurse
    $howto = (Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'Установка.txt')).Replace('{VERSION}', $Version)
    Set-Content -Path (Join-Path $RelDir 'Установка.txt') -Value $howto -NoNewline -Encoding UTF8
    # "$RelDir\*" — содержимое папки без самой папки в корне архива (как в прошлых релизах).
    Compress-Archive -Path "$RelDir\*" -DestinationPath $RelZip

    # ---------- Итог: размеры и SHA-256 (их публикуют рядом с релизом) ----------
    $summary = foreach ($f in @($SetupExe, $RelZip, (Join-Path $win 'SideDeck.exe'), (Join-Path $andr "SideDeck-$Version.apk"))) {
        $item = Get-Item $f
        $hash = (Get-FileHash -Algorithm SHA256 $f).Hash
        ('{0}  {1:N1} МБ  SHA-256 {2}' -f ($item.FullName.Replace($pending, $Release)), ($item.Length / 1MB), $hash)
    }
    Publish-Release $pending $Release $names -Replace:$Force
    $committed = $true
    Write-Step 'Готово'
    $summary | Write-Host
}
finally {
    try {
        if ($pending -and (Test-Path -LiteralPath $pending)) {
            $previous = Join-Path $pending 'previous'
            if ($committed -or -not (Test-Path -LiteralPath $previous) -or -not (Get-ChildItem -LiteralPath $previous -Force)) {
                Assert-InsideRoot $pending
                Remove-Item -LiteralPath $pending -Recurse -Force
            }
        }
    } catch { Write-Warning "Cleanup $pending failed: $_" }
    # Сервер сборки dotnet (VBCSCompiler/MSBuild) тоже остаётся в памяти — гасим.
    # try/catch: если dotnet не найден или упал — не подменять этим настоящую ошибку сборки (или успех).
    try { if ($buildLock) { & dotnet build-server shutdown | Out-Null } } catch { Write-Warning "dotnet build-server shutdown: $_" }
    if ($buildLock) { $buildLock.Dispose() }
    Pop-Location
}
