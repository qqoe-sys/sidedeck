using System.Diagnostics;

namespace SideDeck.Pc;

/// <summary>
/// Окно «Яндекс Музыка» из трея: вставить токен (для текстов песен) или отключить уже подключённый.
/// Пароль от Яндекса SideDeck не спрашивает и никуда не вводит — только токен, который владелец получил сам.
/// </summary>
sealed class YandexDialog : Form
{
    // Страница входа Яндекса для приложения Яндекс Музыки: после входа в адресной строке будет access_token=...
    // Ссылка и порядок — как в README открытой библиотеки yandex-music-api (MarshalX).
    const string AuthUrl = "https://oauth.yandex.ru/authorize?response_type=token&client_id=23cabbbdc6cd418abb4b39c32c41195d";

    public YandexDialog(YandexToken token, Action changed)
    {
        Text = "SideDeck — Яндекс Музыка";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 300);
        Font = new Font("Segoe UI", 9.5f);

        bool connected = token.IsConnected;
        var info = new Label
        {
            Left = 16, Top = 14, Width = 488, Height = 96,
            Text = "Токен — ключ доступа к вашему аккаунту Яндекс Музыки. SideDeck хранит его только на этом " +
                   "компьютере в зашифрованном виде и использует только для поиска текстов песен. Пароль от Яндекса не нужен.\n\n" +
                   (connected ? "Сейчас аккаунт подключён." : "Как получить: откройте ссылку ниже, войдите в Яндекс, " +
                   "затем скопируйте из адресной строки часть после access_token= (до знака &)."),
        };
        var link = new LinkLabel { Left = 16, Top = 114, Width = 488, Text = "Открыть страницу входа Яндекса", Visible = !connected };
        link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(AuthUrl) { UseShellExecute = true });
        var box = new TextBox { Left = 16, Top = 146, Width = 488, UseSystemPasswordChar = true, PlaceholderText = "Вставьте токен", Visible = !connected };
        var error = new Label { Left = 16, Top = 176, Width = 488, ForeColor = Color.Firebrick };

        var ok = new Button { Text = connected ? "Отключить" : "Подключить", Left = 300, Top = 250, Width = 100 };
        var cancel = new Button { Text = "Отмена", Left = 404, Top = 250, Width = 100, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            if (connected)
            {
                token.Delete();
                Log.Write("Яндекс: аккаунт отключён");
            }
            else
            {
                if (!YandexToken.LooksValid(box.Text)) { error.Text = "Это не похоже на токен: нужна строка из букв и цифр без пробелов."; return; }
                try { token.Save(box.Text); }
                catch (Exception e) { error.Text = "Не получилось сохранить: " + e.Message; return; }
                Log.Write("Яндекс: аккаунт подключён"); // сам токен в лог не пишем
            }
            changed();
            DialogResult = DialogResult.OK;
            Close();
        };
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.AddRange(new Control[] { info, link, box, error, ok, cancel });
    }
}
