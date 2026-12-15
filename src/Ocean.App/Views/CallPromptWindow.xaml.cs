using System.Windows;
using System.Windows.Input;
using Ocean.App.Services;
using Ocean.App.ViewModels;

namespace Ocean.App.Views;

/// <summary>
/// Ocean's notice about a call, bottom right of the main screen (the main window is usually closed to the tray during a
/// call). Seen on every desktop, never takes the focus; it goes when answered, closed, or when its view model says so.
/// </summary>
public partial class CallPromptWindow : Window
{
    private readonly CallPromptVm _prompt;
    private readonly AllDesktops _allDesktops;

    private CallPromptWindow(CallPromptVm prompt)
    {
        _prompt = prompt;
        InitializeComponent();
        DataContext = prompt;
        _allDesktops = new AllDesktops(this);
        _allDesktops.Set(true);
        prompt.CloseRequested += Close;
        Closed += (_, _) => { prompt.CloseRequested -= Close; _allDesktops.Dispose(); };
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        SizeChanged += (_, _) => Place();
    }

    public static void Open(CallPromptVm prompt)
    {
        var w = new CallPromptWindow(prompt);
        w.Show();
        w.Place();
    }

    /// <summary>Bottom right of the main screen's work area (screen requests stack there too: this one goes above them).</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        var below = Application.Current.Windows.OfType<ScreenPromptWindow>().Where(w => w.IsVisible).Sum(w => w.ActualHeight + 10);
        Left = area.Right - Width - 16;
        Top = Math.Max(area.Top + 16, area.Bottom - 16 - below - ActualHeight);
    }

    private void Primary_Click(object sender, RoutedEventArgs e) => _prompt.Answer(primary: true);
    private void Secondary_Click(object sender, RoutedEventArgs e) => _prompt.Answer(primary: false);
    private void Dismiss_Click(object sender, RoutedEventArgs e) => _prompt.Answer(primary: null);
}
