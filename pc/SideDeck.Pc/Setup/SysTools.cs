namespace SideDeck.Pc;

/// <summary>
/// Полные пути к системным программам Windows (powershell, schtasks, pnputil, netsh).
/// Зачем: если запускать просто «netsh.exe», Windows ищет файл сначала в папке программы и в текущей папке,
/// потом в папках из PATH. SideDeck бывает запущен с правами админа (задача Планировщика «наивысшие права»,
/// команды --setup от установщика), а PATH и текущую папку может подменить обычный пользователь — тогда
/// подложенный «netsh.exe» выполнился бы от админа. С полным путём C:\Windows\System32\… такое невозможно:
/// эту папку меняют только администраторы.
/// Environment.SystemDirectory у 64-битного SideDeck — настоящая System32 (не SysWOW64).
/// </summary>
static class SysTools
{
    static string Sys(params string[] parts) => Path.Combine([Environment.SystemDirectory, .. parts]);

    public static string PowerShell => Sys("WindowsPowerShell", "v1.0", "powershell.exe");
    public static string Schtasks => Sys("schtasks.exe");
    public static string Pnputil => Sys("pnputil.exe");
    public static string Netsh => Sys("netsh.exe");
}

/// <summary>Версия SideDeck из сборки (её задаёт &lt;Version&gt; в SideDeck.Pc.csproj) — чтобы не дублировать «0.6.0» в коде.</summary>
static class AppVersion
{
    /// <summary>Строка вида «0.6.0».</summary>
    public static string Text { get; } = Format(
        typeof(AppVersion).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion,
        typeof(AppVersion).Assembly.GetName().Version);

    /// <summary>
    /// Чистая функция (её проверяет тест). InformationalVersion у .NET бывает «0.6.0+3f2a…» (после «+» — коммит git) —
    /// берём часть до «+». Нет её — номер сборки Version «0.6.0.0» → три числа «0.6.0». Совсем ничего — «?».
    /// </summary>
    internal static string Format(string? informational, Version? version)
    {
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            var s = (plus >= 0 ? informational[..plus] : informational).Trim();
            if (s.Length > 0) return s;
        }
        return version is null ? "?" : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }
}
