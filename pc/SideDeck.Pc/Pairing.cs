using System.Security.Cryptography;
using System.Text;

namespace SideDeck.Pc;

/// <summary>
/// Спаривание телефона. По Wi-Fi нужен 6-значный код из трея ПК (меняется каждые 5 минут
/// и после успешного ввода), по USB (адрес 127.0.0.1) — без кода. Взамен телефон получает
/// длинный случайный токен и дальше входит им (см. DeviceAuth — сам токен по сети больше не ходит).
///
/// Защита от перебора: после 5 неверных кодов подряд ввод кода закрыт на 30 с для всех (и код меняется).
/// Без паузы перебор 10⁶ вариантов по одному WebSocket занимал бы минуты: смена кода сама по себе
/// не помогает — каждая попытка всё равно угадывает с вероятностью 1/10⁶.
/// С паузой — не больше 5 попыток за 30 с, то есть в среднем недели на угадывание, а код живёт 5 минут.
/// </summary>
public sealed class Pairing
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Lockout = TimeSpan.FromSeconds(30);

    readonly Func<DateTime> _now;
    readonly object _gate = new();
    string _code = "";
    DateTime _codeIssued;
    int _failures;
    DateTime _lockedUntil = DateTime.MinValue;

    public Pairing(Func<DateTime>? now = null) { _now = now ?? (() => DateTime.UtcNow); NewCode(); }

    /// <summary>Код для окна трея. Под тем же замком, что и проверка: трей и сервер работают в разных потоках.</summary>
    public string CurrentCode
    {
        get { lock (_gate) return CurrentCodeLocked(); }
    }

    string CurrentCodeLocked()
    {
        if (_now() - _codeIssued > TimeSpan.FromMinutes(5)) NewCode();
        return _code;
    }

    /// <summary>Ввод кода сейчас закрыт (было 5 ошибок подряд) — телефону показываем «подождите».</summary>
    public bool IsLocked
    {
        get { lock (_gate) return _now() < _lockedUntil; }
    }

    void NewCode()
    {
        _code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        _codeIssued = _now();
        _failures = 0;
    }

    /// <summary>Проверка кода. Пока ввод закрыт — false без проверки (даже верный код ждёт конца паузы).</summary>
    public bool TryCode(string? code)
    {
        lock (_gate)
        {
            if (_now() < _lockedUntil) return false;
            var ok = code is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(code), Encoding.ASCII.GetBytes(CurrentCodeLocked()));
            if (ok) { NewCode(); return true; }
            if (++_failures >= MaxFailures)
            {
                NewCode();
                _lockedUntil = _now() + Lockout;
            }
            return false;
        }
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}

/// <summary>
/// Вход телефона без передачи токена по сети («вызов — ответ»):
///   1) ПК присылает случайный nonce (новый на каждое соединение);
///   2) телефон отвечает id = первые 16 hex SHA-256(токена) и proof = HMAC-SHA256(ключ — токен, данные — nonce);
///   3) ПК ищет у себя токен с таким id и сверяет proof.
/// Зачем: раньше телефон слал сам токен любому, кто ответил на поиск по Wi-Fi. Теперь чужой «ПК» получит
/// только proof для своего nonce — для настоящего ПК (у него будет другой nonce) он бесполезен.
/// Тот же алгоритм на телефоне — DeviceAuth в Connection.kt.
/// </summary>
public static class DeviceAuth
{
    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string TokenId(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16].ToLowerInvariant();

    public static string Proof(string token, string nonce) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();

    /// <summary>Найти спаренный телефон по ответу на вызов. null — ответ не подходит ни к одному токену.</summary>
    public static string? Verify(IEnumerable<string> tokens, string? id, string? proof, string nonce)
    {
        if (string.IsNullOrEmpty(id) || proof is not { Length: 64 }) return null;
        foreach (var token in tokens)
        {
            if (TokenId(token) != id) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Proof(token, nonce)), Encoding.ASCII.GetBytes(proof)))
                return token;
        }
        return null;
    }
}
