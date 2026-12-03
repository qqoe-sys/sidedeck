using System.Text.RegularExpressions;

namespace SideDeck.Pc;

/// <summary>Что делать с приложением SideDeck на телефоне.</summary>
public enum ApkAction { Skip, Install, Update }

/// <summary>Стоит ли приложение на телефоне: стоит / не стоит / не ясно (телефон не ответил — спросим позже).</summary>
public enum PackagePresence { Installed, Absent, Unknown }

/// <summary>
/// Логика «поставить/обновить Android-приложение с ПК». APK лежит рядом с exe (android\SideDeck.apk),
/// рядом файл SideDeck.apk.version с одним числом — versionCode этого APK.
/// Здесь только чистая логика (разбор, решение, одна попытка на подключение); сам adb вызывает AdbWatcher.
/// </summary>
public static class ApkUpdater
{
    public const string Package = "com.sidedeck.app";

    /// <summary>Номер версии из «adb shell dumpsys package»: строка «versionCode=8 minSdk=24 …». Пакета нет — null.</summary>
    public static int? ParseVersionCode(string dumpsys)
    {
        var m = Regex.Match(dumpsys ?? "", @"versionCode=(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    /// <summary>
    /// Решение: нет своего APK — ничего не делаем (сборка для разработки); на телефоне пусто — ставим;
    /// на телефоне старее — обновляем; такая же или новее (например, поставили сборку из Android Studio) — не трогаем.
    /// </summary>
    public static ApkAction Decide(int? installed, int? bundled)
    {
        if (bundled is null) return ApkAction.Skip;
        if (installed is null) return ApkAction.Install;
        return installed < bundled ? ApkAction.Update : ApkAction.Skip;
    }

    /// <summary>
    /// Ответ «adb install» про конфликт подписи: приложение на телефоне подписано другим ключом
    /// (например, debug-сборка из Android Studio), поверх него обновиться нельзя.
    /// </summary>
    public static bool IsIncompatibleSignature(string adbInstallOutput) =>
        (adbInstallOutput ?? "").Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.Ordinal);

    /// <summary>
    /// Стоит ли приложение на телефоне — по ответу «adb shell pm path com.sidedeck.app» (чистая функция, её проверяет тест).
    /// Почему не по тексту dumpsys: фраза «Unable to find package» есть не на всех телефонах (на новых Android и у
    /// некоторых производителей её нет), а код возврата pm path одинаков везде:
    ///   код 0 и строка «package:/data/app/…» → Installed (стоит);
    ///   код -1 (adb не ответил за отведённое время) → Unknown (повторим позже);
    ///   в выводе ошибка самого adb («error: device offline», «adb: …») или служба пакетов ещё не запустилась
    ///   («Can't find service: package» — бывает сразу после разрешения отладки) → Unknown;
    ///   остальное (код ≠ 0 или пустой ответ) → Absent (не стоит).
    /// </summary>
    public static PackagePresence ParsePresence(int code, string output)
    {
        output ??= "";
        if (code < 0) return PackagePresence.Unknown;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Any(l => l.StartsWith("error:", StringComparison.OrdinalIgnoreCase) ||
                           l.StartsWith("adb:", StringComparison.OrdinalIgnoreCase) ||
                           l.Contains("Can't find service", StringComparison.OrdinalIgnoreCase)))
            return PackagePresence.Unknown;
        if (code == 0 && lines.Any(l => l.StartsWith("package:", StringComparison.Ordinal))) return PackagePresence.Installed;
        return PackagePresence.Absent;
    }

    /// <summary>Текст уведомления, когда «adb install» отказал не из-за подписи (нет места, запрет установки по USB и т. п.).</summary>
    public static string InstallFailedNotice(string version) =>
        Lang.T($"Не удалось поставить приложение на телефон — поставьте SideDeck-{version}.apk вручную (подробности в журнале)",
            $"Could not install the app on the phone — install SideDeck-{version}.apk manually (details in the log)");

    /// <summary>Сколько кругов (по 3 с) ждать готовности телефона, прежде чем отложить установку до переподключения.</summary>
    public const int MaxPendingAttempts = 10;

    /// <summary>Чистое правило повтора: сделано попыток attempts — пробовать ещё? (10 кругов ≈ 30 с)</summary>
    public static bool ShouldRetry(int attempts, int max = MaxPendingAttempts) => attempts < max;

    /// <summary>Читает versionCode из файла (только число; BOM и перевод строки отбрасываем). Нет файла или мусор — null.</summary>
    public static int? ReadBundledVersion(string versionFile)
    {
        try
        {
            if (!File.Exists(versionFile)) return null;
            var text = File.ReadAllText(versionFile).Trim().TrimStart('﻿').Trim();
            return int.TryParse(text, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Одна попытка на подключение телефона: серийник кладётся в «уже пробовали» (AdbWatcher забывает его
    /// при отключении телефона), второй вызов для того же серийника ничего не делает — так конфликт подписи
    /// не будет мигать уведомлением каждые 3 секунды. Настоящий adb приходит делегатами, поэтому проверяется тестом.
    /// </summary>
    /// <param name="queryPath">выполняет «adb shell pm path com.sidedeck.app» → (код возврата, вывод)</param>
    /// <param name="queryDumpsys">возвращает вывод «dumpsys package com.sidedeck.app» (нужен только ради versionCode)</param>
    /// <param name="install">выполняет «adb install -r» и возвращает весь вывод (stdout+stderr)</param>
    /// <param name="notice">текст для уведомления в трее</param>
    /// <param name="version">версия SideDeck для текста уведомления («поставьте SideDeck-0.6.0.apk вручную»)</param>
    /// <returns>true — попытка была сделана сейчас, false — пропущена</returns>
    internal static async Task<bool> EnsureOnceAsync(
        string serial, ISet<string> attempted, int? bundled,
        Func<Task<(int code, string output)>> queryPath, Func<Task<string>> queryDumpsys,
        Func<Task<string>> install, Action<string> notice, bool quiet = false, string? version = null)
    {
        if (attempted.Contains(serial)) return false;
        if (bundled is null) { attempted.Add(serial); return false; } // своего APK нет — шаг пропущен молча

        // 1) Стоит ли вообще — по коду pm path. Не ясно (adb не ответил, служба пакетов не готова) — не повод ставить:
        //    серийник не помечаем, повтор на следующем круге (AdbWatcher, до 10 раз).
        var (pathCode, pathOut) = await queryPath();
        var presence = ParsePresence(pathCode, pathOut);
        int? installed = null;
        if (presence == PackagePresence.Installed)
        {
            // 2) Стоит — какой версии: versionCode из dumpsys. Не прочитали — тоже «не ясно» (ставить поверх вслепую
            //    нельзя: вдруг там уже новее, например сборка из Android Studio).
            installed = ParseVersionCode(await queryDumpsys());
            if (installed is null) presence = PackagePresence.Unknown;
        }
        if (presence == PackagePresence.Unknown)
        {
            if (!quiet) Log.Write($"APK: телефон {serial}: телефон не дал ответа про приложение (pm path код {pathCode}) — повторю на следующих кругах");
            return false;
        }
        attempted.Add(serial);
        var action = Decide(installed, bundled);
        Log.Write($"APK: телефон {serial}: на телефоне {(installed?.ToString() ?? "нет")}, в комплекте {bundled} → {action}");
        if (action == ApkAction.Skip) return true;

        var output = await install();
        if (output.Contains("Success", StringComparison.Ordinal))
        {
            Log.Write($"APK: телефон {serial}: установка прошла ({action})");
            notice(Lang.T("На телефон поставлена новая версия SideDeck", "A new version of SideDeck was installed on the phone"));
        }
        else if (IsIncompatibleSignature(output))
        {
            Log.Write($"APK: телефон {serial}: другая подпись, обновление невозможно");
            notice(Lang.T("На телефоне стоит SideDeck с другой подписью — удалите его на телефоне и подключите снова",
                "The phone has SideDeck with a different signature — uninstall it on the phone and reconnect"));
        }
        else
        {
            // Другие отказы (нет места, телефон запретил установку по USB и т.п.): подробности — в журнал,
            // а человеку короткое уведомление, что делать (иначе он не узнает, почему приложение не появилось).
            Log.Write($"APK: телефон {serial}: установка не удалась: {output.Trim()}");
            notice(InstallFailedNotice(version ?? AppVersion.Text));
        }
        return true;
    }
}
