using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using DroverSwitch.Services;

namespace DroverSwitch.ViewModels;

public class BrowserItemViewModel : INotifyPropertyChanged
{
    public BrowserItemViewModel(InstalledBrowser browser)
    {
        Browser = browser;
        Icon = BrowserLocator.IconOf(browser.ExePath);
    }

    public InstalledBrowser Browser { get; }
    public string Name => Browser.Name;
    public ImageSource? Icon { get; }
    public string Hint => Browser.Name + (Browser.IsDefault ? " — браузер по умолчанию" : "") +
                          (Browser.IsGecko ? " (расширения из Firefox Add-ons)" : " (расширения из Chrome Web Store)");

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
