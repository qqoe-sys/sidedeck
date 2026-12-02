using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SideDeck.Pc;

/// <summary>
/// Токен Яндекс Музыки для поиска текстов песен. Хранится ТОЛЬКО на этом ПК и только зашифрованным:
/// DPAPI (ProtectedData, CurrentUser) — расшифровать его может лишь эта учётная запись Windows на этом ПК.
/// В config.json и в лог токен не попадает, на телефон не уходит. «Отключить» удаляет файл.
/// </summary>
public sealed partial class YandexToken(string? dir = null)
{
    // Добавочная «соль» шифрования: чужая программа, расшифровывающая наши DPAPI-блоки без неё, получит ошибку.
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SideDeck.Yandex");

    string Dir => dir ?? ConfigStore.Dir;
    string FilePath => Path.Combine(Dir, "yandex.token");

    /// <summary>Расшифрованный токен или null (файла нет, он битый или зашифрован под другим пользователем).</summary>
    public string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            var s = Encoding.UTF8.GetString(plain);
            return LooksValid(s) ? s.Trim() : null;
        }
        catch { return null; } // битый файл — считаем, что токена нет; ничего не роняем
    }

    /// <summary>Зашифровать и сохранить (через временный файл — обрыв записи не оставит полфайла).</summary>
    public void Save(string token)
    {
        SafeFiles.EnsureDir(Dir);
        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), Entropy, DataProtectionScope.CurrentUser);
        var tmp = FilePath + ".tmp";
        SafeFiles.PrepareTarget(tmp);
        File.WriteAllBytes(tmp, blob);
        SafeFiles.PrepareTarget(FilePath);
        File.Move(tmp, FilePath, true);
    }

    public void Delete()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (Exception e) { Log.Write("Яндекс: не удалось удалить токен: " + e.Message); }
    }

    public bool IsConnected => Load() is not null;

    // Только безопасные символы токена OAuth: буквы, цифры, _ - .
    [GeneratedRegex(@"^[A-Za-z0-9_\-.]{20,200}$")]
    private static partial Regex TokenRx();

    /// <summary>Похоже ли на токен (после обрезки пробелов): 20…200 символов из [A-Za-z0-9_-.].</summary>
    public static bool LooksValid(string s) => TokenRx().IsMatch((s ?? "").Trim());

    /// <summary>Чтобы токен случайно не попал в лог через интерполяцию строки.</summary>
    public override string ToString() => IsConnected ? "YandexToken(подключён)" : "YandexToken(нет)";
}
