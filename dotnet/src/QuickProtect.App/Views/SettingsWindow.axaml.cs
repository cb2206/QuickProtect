using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using QuickProtect.App.ViewModels;

namespace QuickProtect.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Icon = ApertureIcon.CreateForWindow();
        // Hyprland would tile Settings beside the floating panel overlay; float it
        // centered above, like the panel.
        if (Platform.Hyprland.IsRunning)
        {
            Platform.Hyprland.FloatWindow(this);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        // Give the view model a way to open a native folder picker.
        DataContextChanged += (_, _) =>
        {
            if (DataContext is SettingsViewModel vm)
            {
                vm.PickFolderAsync = PickFolderAsync;
                // Notifications may have been allowed in the system's settings meanwhile.
                Activated += (_, _) => { if (vm.IsAlertsSection) vm.Alerts.RefreshAccess(); };
                vm.ConfirmAsync = (title, message, confirm) => ConfirmWindow.ShowAsync(this, title, message, confirm);
            }
        };
    }

    private async Task<string?> PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Localization.Loc.Get("Choose a folder for saved snapshots"),
            AllowMultiple = false
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    // While recording a global shortcut, capture the next key combo here (tunneling
    // so it fires before a TextBox swallows the key).
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is SettingsViewModel { IsRecordingHotkey: true } vm)
        {
            vm.CaptureHotkey(e.Key, e.KeyModifiers);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
