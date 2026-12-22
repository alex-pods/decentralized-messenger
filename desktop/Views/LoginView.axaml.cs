using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace MessengerDesktop.Views;

public partial class LoginView : UserControl
{
    bool _reveal;
    LoginViewModel? _observed;

    public LoginView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            if (DataContext is not LoginViewModel model) return;
            _observed = model;
            model.PropertyChanged += OnLoginChanged;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsEffectivelyVisible) return;
                if (model.ShowConnection) ServerBox.Focus();
                else (model.IsReauthentication ? PasswordBox : LoginBox).Focus();
            }, DispatcherPriority.Loaded);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_observed != null) _observed.PropertyChanged -= OnLoginChanged;
            _observed = null;
        };
    }

    void OnLoginChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not LoginViewModel model) return;
        if (e.PropertyName == nameof(LoginViewModel.ShowConnection) && model.ShowConnection && !model.Busy)
            Dispatcher.UIThread.Post(() =>
            {
                if (ServerBox.IsEffectivelyVisible) ServerBox.Focus();
            }, DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(LoginViewModel.ConnectionError) && model.ConnectionError != null)
            Dispatcher.UIThread.Post(() =>
            {
                if (ServerProblem.IsEffectivelyVisible) ServerProblem.BringIntoView();
            }, DispatcherPriority.Loaded);
    }

    async void OpenReplication(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            await new Dialogs.ReplicationWindow(ServerBox.Text ?? "").ShowDialog(owner);
    }

    void OnLoginKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        PasswordBox.Focus();
        e.Handled = true;
    }

    void OnTogglePassword(object? sender, RoutedEventArgs e)
    {
        _reveal = !_reveal;
        PasswordBox.PasswordChar = _reveal ? '\0' : '•';
        EyeOpen.IsVisible = !_reveal;
        EyeClosed.IsVisible = _reveal;
        if (sender is Control button) Avalonia.Automation.AutomationProperties.SetName(button, _reveal ? "Скрыть пароль" : "Показать пароль");
        e.Handled = true;
    }
}
