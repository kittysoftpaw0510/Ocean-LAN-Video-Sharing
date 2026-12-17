using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

public partial class SettingsView : UserControl
{
    private bool _syncing;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is SettingsViewModel old) old.PropertyChanged -= Vm_PropertyChanged;
        if (e.NewValue is SettingsViewModel vm)
        {
            vm.PropertyChanged += Vm_PropertyChanged;
            SyncFromVm(vm);
        }
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Secret) && sender is SettingsViewModel vm) SyncFromVm(vm);
    }

    private void SyncFromVm(SettingsViewModel vm)
    {
        if (_syncing || SecretBox.Password == vm.Secret) return;
        _syncing = true;
        try { SecretBox.Password = vm.Secret; } finally { _syncing = false; }
    }

    // ------------------------------------------------------------------ the Messages shortcut: click, then press the keys

    private void ShortcutBox_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm) return;
        vm.ShortcutCapturing = true;
        ShortcutBox.Focus();
    }

    private void ShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not SettingsViewModel { ShortcutCapturing: true } vm) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { vm.ShortcutCapturing = false; return; }
        // (Ctrl, Alt... alone: the key comes with them)
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        vm.TryShortcut(Keyboard.Modifiers, key);
    }

    private void ShortcutBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is SettingsViewModel { ShortcutCapturing: true } vm) vm.ShortcutCapturing = false;
    }

    private void SecretBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || DataContext is not SettingsViewModel vm) return;
        _syncing = true;
        try { vm.Secret = SecretBox.Password; } finally { _syncing = false; }
    }

    private void ToggleSecret_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.ShowSecret = !vm.ShowSecret;
    }
}
