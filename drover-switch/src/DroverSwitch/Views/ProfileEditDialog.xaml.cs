using System.Windows;
using DroverSwitch.Models;
using DroverSwitch.Services;
using Wpf.Ui.Appearance;

namespace DroverSwitch.Views;

public partial class ProfileEditDialog : Wpf.Ui.Controls.FluentWindow
{
    /// <summary>Name the profile had when the dialog opened; null when adding a brand-new one.</summary>
    public string? OriginalName { get; }

    /// <summary>Set to the saved values when the user clicks "Сохранить"; left untouched on cancel.</summary>
    public ProxyProfile? Result { get; private set; }

    public ProfileEditDialog(ProxyProfile? existing)
    {
        InitializeComponent();
        ApplicationThemeManager.Apply(this);

        OriginalName = existing?.Name;

        NameBox.Text = existing?.Name ?? "";
        UrlBox.Text = existing?.ProxyUrl ?? "";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var url = UrlBox.Text.Trim();

        // Токен X Swift вместо адреса — расшифровываем в обычный адрес, имя берём из токена
        if (Services.XSwiftToken.LooksLike(url))
        {
            var cfg = Services.XSwiftToken.Decrypt(url);
            if (cfg is null || cfg.Scheme is not ("http" or "socks5"))
            {
                ShowError("Не удалось расшифровать токен X Swift (или это HTTPS-прокси — Drover его не поддерживает).");
                return;
            }
            url = Services.XSwiftToken.ToUrl(cfg);
            if (name.Length == 0)
                name = cfg.Label.Length > 0 ? cfg.Label : $"{cfg.Host}:{cfg.Port}";
        }

        if (name.Length == 0)
        {
            ShowError("Укажите название конфига.");
            return;
        }

        if (url.Length > 0 && !ParsedProxy.Parse(url).IsSpecified)
        {
            ShowError("Не удалось разобрать адрес прокси. Проверьте формат.");
            return;
        }

        Result = new ProxyProfile { Name = name, ProxyUrl = url };

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
