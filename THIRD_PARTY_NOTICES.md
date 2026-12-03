# Сторонние компоненты SideDeck

Лицензия MIT в корне распространяется на собственный код SideDeck. Сторонние материалы сохраняют условия и авторство правообладателей.

## Файлы в репозитории

| Компонент | Лицензия | Уведомления и исходники |
| --- | --- | --- |
| Manrope | SIL OFL 1.1 | [Лицензия в проекте](android/licenses/Manrope-OFL.txt), [Google Fonts](https://github.com/google/fonts/tree/main/ofl/manrope) |
| Orbitron | SIL OFL 1.1 | [Лицензия в проекте](android/licenses/Orbitron-OFL.txt), [Google Fonts](https://github.com/google/fonts/tree/main/ofl/orbitron) |
| Gradle Wrapper 9.1.0 | Apache 2.0 | [Текст лицензии](installer/Лицензии/Apache-2.0.txt), [Gradle](https://github.com/gradle/gradle), [контрольные суммы](https://gradle.org/release-checksums/) |

Android-сборка включает тексты лицензий обоих шрифтов. Файлы шрифтов сохранены без изменений.

## Зависимости сборки и установки

- **Windows.** Прямые версии зависимостей перечислены в [SideDeck.Pc.csproj](pc/SideDeck.Pc/SideDeck.Pc.csproj): LibreHardwareMonitorLib (MPL 2.0; с ним приходят HidSharp — Apache 2.0, RAMSPDToolkit-NDD, DiskInfoToolkit и BlackSharp.Core — MPL 2.0, Mono.Posix.NETStandard — MIT), NAudio.Wasapi (MIT), Microsoft.Diagnostics.Tracing.TraceEvent (MIT), Vortice.Windows и SharpGen.Runtime (MIT). LibreHardwareMonitorLib распространяется по MPL 2.0. Ссылки на исходники, условия основных транзитивных зависимостей и тексты лицензий приведены в [уведомлениях сборки](installer/Сторонние%20компоненты.txt) и [каталоге лицензий](installer/Лицензии/). При распространении бинарников MPL-компонентов проверь доступность соответствующих версий исходников и укажи их получателям. [Требования MPL 2.0](https://www.mozilla.org/en-US/MPL/2.0/)
- **Android.** Kotlin, AndroidX (в том числе androidx.palette), Jetpack Compose, Material Icons и OkHttp (все — Apache 2.0) используются как зависимости сборки; JUnit 4 (EPL 1.0) — только для тестов, в приложение не входит. Версии указаны в [build.gradle.kts](android/app/build.gradle.kts) и [настройках плагинов](android/build.gradle.kts). Android SDK подчиняется условиям поставщика. [Условия Android SDK](https://developer.android.com/studio/terms)
- **Драйверы и инструменты.** В репозитории их нет. Установщик Windows со страницы Releases несёт в себе без изменений: `adb.exe` с библиотеками из Android Platform-Tools (с файлом NOTICE), драйвер Virtual Display Driver (MIT) и официальный установщик PawnIO (драйвер — GPL 2.0); тексты лицензий лежат рядом в папке «Лицензии». Сам установщик собран Inno Setup. Право распространять Platform-Tools (условия Android SDK) и установщик PawnIO мы не подтвердили юридически — если это важно, ставьте их сами из официальных источников. [Android Platform-Tools](https://developer.android.com/tools/releases/platform-tools), [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), [PawnIO](https://github.com/namazso/PawnIO), [условия Inno Setup](https://jrsoftware.org/isorder.php)

## Сетевые сервисы

SideDeck не включает чужие данные или код этих сервисов, а только обращается к ним с ПК пользователя, если в настройках включён поиск обложек или текстов: Яндекс Музыка (`api.music.yandex.net`; тексты — только по токену, который пользователь вводит сам), Apple iTunes Search API, Deezer API, LRCLIB (`lrclib.net`). Найденные обложки и тексты показываются только на телефоне пользователя и не распространяются. Пользуясь этими функциями, человек соглашается и с условиями самих сервисов. API Яндекс Музыки неофициальный.

## Локальный установщик Windows

`installer/build.ps1` описывает сборку на ПК разработчика. Ему нужны локальные инструменты в `tools/` и собственная конфигурация подписи Android. [Описание компонентов установщика](installer/Лицензии-добавка.txt)

Проверка исходников и сборка CI не заменяют аудит комплекта для распространения. Перед отдельным релизом установщика проверь условия SDK, драйверов и сборочного инструмента, разрешения на распространение каждого бинарника, уведомления и доступность исходников по применимым лицензиям.
