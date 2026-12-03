using System.Diagnostics;

namespace SideDeck.Pc;

/// <summary>
/// Окно «Яндекс Музыка» из трея: вставить токен (для текстов песен) или отключить уже подключённый.
/// Пароль от Яндекса SideDeck не спрашивает и никуда не вводит — только токен, который владелец получил сам.
/// </summary>
sealed class YandexDialog : Form
{
    // Инструкция «как получить токен» из документации открытой библиотеки yandex-music-api (MarshalX):
    // там несколько способов, и её поддерживают в актуальном виде лучше, чем зашитая сюда ссылка на вход.
    const string AuthUrl = "https://ym.marshal.dev/token";

    public YandexDialog(YandexToken token, Action changed)
    {
        Text = Lang.T("SideDeck — Яндекс Музыка", "SideDeck — Yandex Music");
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
            Text = Lang.T(
                "Токен — ключ доступа к вашему аккаунту Яндекс Музыки. SideDeck хранит его только на этом " +
                "компьютере в зашифрованном виде и использует только для поиска текстов песен. Пароль от Яндекса не нужен.\n\n" +
                (connected ? "Сейчас аккаунт подключён." : "Как получить: откройте инструкцию по ссылке ниже, " +
                "получите токен одним из способов и вставьте его в поле."),
                "A token is an access key to your Yandex Music account. SideDeck keeps it only on this PC, " +
                "encrypted, and uses it only to look up song lyrics. Your Yandex password is not needed.\n\n" +
                (connected ? "The account is connected now." : "How to get one: open the guide below, " +
                "get a token by any of the methods and paste it into the field.")),
        };
        var link = new LinkLabel { Left = 16, Top = 114, Width = 488, Text = Lang.T("Как получить токен (инструкция yandex-music-api)", "How to get a token (yandex-music-api guide)"), Visible = !connected };
        link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(AuthUrl) { UseShellExecute = true });
        var box = new TextBox { Left = 16, Top = 146, Width = 488, UseSystemPasswordChar = true, PlaceholderText = Lang.T("Вставьте токен", "Paste the token"), Visible = !connected };
        var error = new Label { Left = 16, Top = 176, Width = 488, ForeColor = Color.Firebrick };

        var ok = new Button { Text = connected ? Lang.T("Отключить", "Disconnect") : Lang.T("Подключить", "Connect"), Left = 300, Top = 250, Width = 100 };
        var cancel = new Button { Text = Lang.T("Отмена", "Cancel"), Left = 404, Top = 250, Width = 100, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            if (connected)
            {
                token.Delete();
                Log.Write("Яндекс: аккаунт отключён");
            }
            else
            {
                if (!YandexToken.LooksValid(box.Text)) { error.Text = Lang.T("Это не похоже на токен: нужна строка из букв и цифр без пробелов.",
                    "This does not look like a token: it should be letters and digits without spaces."); return; }
                try { token.Save(box.Text); }
                catch (Exception e) { error.Text = Lang.T("Не получилось сохранить: ", "Could not save: ") + e.Message; return; }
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
