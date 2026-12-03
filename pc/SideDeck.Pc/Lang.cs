using System.Globalization;

namespace SideDeck.Pc;

/// <summary>
/// Язык того, что видит человек на ПК (трей, окна, сообщения телефону): русский или английский.
/// Выбирается на телефоне и приходит в сообщении settings {lang}; до первого подключения — по языку Windows.
/// Журнал (sidedeck.log) всегда пишется по-русски — он для разбора, а не для интерфейса.
/// </summary>
public static class Lang
{
    // volatile: язык меняет поток сервера, читают поток трея и потоки сообщений.
    static volatile bool _en = !IsRussianWindows();

    /// <summary>Сменился язык — трей перерисовывает подписи.</summary>
    public static event Action? Changed;

    public static bool English => _en;
    public static string Tag => _en ? "en" : "ru";

    /// <summary>Строка на текущем языке: T("Выход", "Exit").</summary>
    public static string T(string ru, string en) => _en ? en : ru;

    /// <summary>Применить сохранённый выбор (null — язык Windows). Возвращает false для неизвестного тега.</summary>
    public static bool Set(string? tag)
    {
        bool en;
        if (tag is null) en = !IsRussianWindows();
        else if (tag == "en") en = true;
        else if (tag == "ru") en = false;
        else return false;
        if (en == _en) return true;
        _en = en;
        Changed?.Invoke();
        return true;
    }

    static bool IsRussianWindows() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ru" or "be" or "uk" or "kk";
}
