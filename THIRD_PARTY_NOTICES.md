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

- **Windows.** Прямые версии зависимостей перечислены в [SideDeck.Pc.csproj](pc/SideDeck.Pc/SideDeck.Pc.csproj). LibreHardwareMonitorLib распространяется по MPL 2.0. Ссылки на исходники, условия основных транзитивных зависимостей и тексты лицензий приведены в [уведомлениях сборки](installer/Сторонние%20компоненты.txt) и [каталоге лицензий](installer/Лицензии/). При распространении бинарников MPL-компонентов проверь доступность соответствующих версий исходников и укажи их получателям. [Требования MPL 2.0](https://www.mozilla.org/en-US/MPL/2.0/)
- **Android.** Kotlin, AndroidX, Jetpack Compose, Material Icons и OkHttp используются как зависимости сборки. Версии указаны в [build.gradle.kts](android/app/build.gradle.kts) и [настройках плагинов](android/build.gradle.kts). Android SDK подчиняется условиям поставщика. [Условия Android SDK](https://developer.android.com/studio/terms)
- **Драйверы и инструменты.** Android Platform-Tools, Virtual Display Driver, PawnIO и Inno Setup устанавливаются отдельно из официальных источников. Право распространять исходники драйвера и право распространять его установщик проверяются отдельно. [Android Platform-Tools](https://developer.android.com/tools/releases/platform-tools), [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), [PawnIO](https://github.com/namazso/PawnIO), [условия Inno Setup](https://jrsoftware.org/isorder.php)

## Локальный установщик Windows

`installer/build.ps1` описывает сборку на ПК разработчика. Ему нужны локальные инструменты в `tools/` и собственная конфигурация подписи Android. [Описание компонентов установщика](installer/Лицензии-добавка.txt)

Проверка исходников и сборка CI не заменяют аудит комплекта для распространения. Перед отдельным релизом установщика проверь условия SDK, драйверов и сборочного инструмента, разрешения на распространение каждого бинарника, уведомления и доступность исходников по применимым лицензиям.
