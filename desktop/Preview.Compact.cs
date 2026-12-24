using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MessengerDesktop.Appearance;

namespace MessengerDesktop;

public static partial class Preview
{
    static async Task AuditLogin(Window window, Navigator nav)
    {
        foreach (var theme in ThemeSettings.Presets.Take(2))
        foreach (var width in new[] { 360, 1180 })
        foreach (var registration in new[] { false, true })
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ThemeSettings.Apply(theme); Resize(window, width); window.Height = 780;
                if (window.DataContext is LoginViewModel login)
                {
                    login.IsRegistration = registration; login.Error = null; login.ConnectionError = null; login.ShowConnection = false;
                }
            });
            await Task.Delay(100);
            await Shot(window, $"audit-{(registration ? "register" : "login")}-{(theme.Dark ? "dark" : "light")}-{width}");
        }
        var view = window.GetVisualDescendants().OfType<Views.LoginView>().Single();
        var model = (LoginViewModel)window.DataContext!;
        var loginBox = view.FindControl<TextBox>("LoginBox")!;
        var passwordBox = view.FindControl<TextBox>("PasswordBox")!;
        var serverBox = view.FindControl<TextBox>("ServerBox")!;
        var endpoint = model.Server;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            model.IsRegistration = false;
            Resize(window, 360);
            window.Height = window.MinHeight;
            loginBox.Focus();
            PressKey(loginBox, Key.Enter);
        });
        await Until(() => passwordBox.IsFocused && !model.Busy, "Enter in login did not move to password");
        await OnUiAsync(() => model.SubmitCommand.ExecuteAsync(null));
        Expect(model.LoginError != null && model.ConnectionError == null, "Missing login error was not assigned to its field");
        await Dispatcher.UIThread.InvokeAsync(() => model.Login = "testlogin");
        await OnUiAsync(() => model.SubmitCommand.ExecuteAsync(null));
        Expect(model.LoginError == null && model.PasswordError != null, "Password validation was not assigned to its field");
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ThemeSettings.Apply(theme);
                model.Password = "Synthetic-test-password";
                model.Server = "http://example.test/messenger";
            });
            await OnUiAsync(() => model.SubmitCommand.ExecuteAsync(null));
            await Until(() => model.ShowConnection && model.ConnectionError?.Contains("HTTPS") == true &&
                serverBox.Classes.Contains("invalid") && view.FindControl<TextBlock>("ServerProblem")!.IsEffectivelyVisible,
                "Invalid server address was not presented with the server field");
            await Shot(window, $"audit-login-server-{(theme.Dark ? "dark" : "light")}-short");
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            model.Login = model.Password = "";
            model.Server = endpoint; model.ShowConnection = false;
            Resize(window, 1180); window.Height = 780;
        });
        await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(ThemeSettings.Presets[0]));
        var tag = "auth" + Guid.NewGuid().ToString("N")[..10];
        var password = Guid.NewGuid().ToString("N");
        await OnUiAsync(async () =>
        {
            model.Server = Server!;
            model.Login = tag;
            model.Password = password;
            model.SwitchModeCommand.Execute(null);
            await model.SubmitCommand.ExecuteAsync(null);
        });
        await Until(() => window.DataContext is ShellViewModel registered && registered.UserTag == "@" + tag,
            "Registration form did not open the registered account");
        await OnUiAsync(() => nav.Accounts!.LogoutAsync((ShellViewModel)window.DataContext!));
        var next = window.DataContext as LoginViewModel ?? throw new Exception("Sign-out did not return to login");
        Expect(next.CanSwitchMode && !next.IsReauthentication, "Signing out locked the general login form to the previous account");
        await OnUiAsync(async () =>
        {
            next.IsRegistration = true;
            next.Login = tag;
            next.Password = password;
            await next.SubmitCommand.ExecuteAsync(null);
            Expect(next.LoginError == "Этот логин уже занят", "Duplicate registration did not mark the login field");
            next.SwitchModeCommand.Execute(null);
            next.Password = "wrong-password";
            await next.SubmitCommand.ExecuteAsync(null);
            Expect(next.Error == "Неверный логин или пароль", "Failed sign-in did not explain how to recover");
            next.Password = password;
            await next.SubmitCommand.ExecuteAsync(null);
        });
        await Until(() => window.DataContext is ShellViewModel signedIn && signedIn.UserTag == "@" + tag,
            "Sign-in form did not open the existing account");
        await OnUiAsync(() => nav.Accounts!.LogoutAsync((ShellViewModel)window.DataContext!));
        Console.WriteLine("PASS login UI: Enter, field validation, address error, registration, duplicate login, wrong password, sign-in and logout");
    }

    static async Task AuditCompactScreens(Window window, ShellViewModel vm)
    {
        var shell = await Dispatcher.UIThread.InvokeAsync(() => window.GetVisualDescendants().OfType<Views.ShellView>().Single());
        var scroll = shell.FindControl<ScrollViewer>("OverlayScroll")!;
        var header = shell.FindControl<Grid>("OverlayHeader")!;
        var submit = shell.FindControl<Button>("SubmitGroup")!;
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var suffix = theme.Dark ? "dark" : "light";
            await Dispatcher.UIThread.InvokeAsync(() => { ThemeSettings.Apply(theme); Resize(window, 360); window.Height = 600; });
            foreach (var screen in new[] { "direct", "group", "profile", "members", "forward" })
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    OpenPreviewScreen(vm, screen); vm.Error = null;
                    vm.GroupTitle = "Поездка на выходные";
                });
                await Task.Delay(150);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!scroll.IsEffectivelyVisible) return;
                    var content = scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
                    var bar = scroll.GetVisualDescendants().OfType<ScrollBar>()
                        .First(item => item.Orientation == Avalonia.Layout.Orientation.Vertical);
                    if (!bar.IsEffectivelyVisible) return;
                    var edge = content.TranslatePoint(new Point(content.Bounds.Width, 0), scroll)!.Value.X;
                    var barStart = bar.TranslatePoint(new Point(), scroll)!.Value.X;
                    Expect(edge <= barStart + .5 && bar.Bounds.Width <= 13.5, $"Scrollbar does not fit the {screen} dialog gutter");
                    var track = bar.GetVisualDescendants().OfType<Track>().Single();
                    track.IncreaseButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Expect(scroll.Offset.Y > 0, $"Scrollbar track could not scroll the {screen} dialog");
                    scroll.ScrollToHome();
                });
                await Shot(window, $"audit-{screen}-{suffix}-360");
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                window.Height = window.MinHeight;
                vm.ResetWorkspace();
                vm.Overlay = "group";
            });
            await Until(() => submit.IsEffectivelyVisible && window.ClientSize.Height <= window.MinHeight + 1,
                "Group footer is unavailable at minimum height");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scrollerBottom = scroll.TranslatePoint(new Point(0, scroll.Bounds.Height), window)!.Value.Y;
                var buttonTop = submit.TranslatePoint(new Point(), window)!.Value.Y;
                var titleBottom = header.TranslatePoint(new Point(0, header.Bounds.Height), window)!.Value.Y;
                var scrollerTop = scroll.TranslatePoint(new Point(), window)!.Value.Y;
                Expect(titleBottom <= scrollerTop && scrollerBottom <= buttonTop &&
                    buttonTop + submit.Bounds.Height <= window.ClientSize.Height, "Group header, body and footer overlap");
            });
            await Shot(window, $"audit-group-{suffix}-short");
            await Dispatcher.UIThread.InvokeAsync(() => window.Height = 600);
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseOverlayCommand.Execute(null));
            await Shot(window, $"audit-chat-{suffix}-360");
            var appearance = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var dialog = new AppearanceWindow(vm.ThemeApi, vm.CurrentUserId) { Width = 360, Height = 600 };
                dialog.Show(window); return dialog;
            });
            await Task.Delay(150);
            await Shot(appearance, $"audit-appearance-{suffix}-360");
            await SelectAppearanceSection(appearance, 2);
            var (link, copy) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var elements = appearance.GetVisualDescendants();
                return (elements.OfType<TextBox>().Single(box => box.Name == "ThemeLink"),
                    elements.OfType<Button>().Single(button => Equals(button.Content, "Копировать ссылку")));
            });
            await Until(() => !copy.IsEnabled, "Copy is available before a theme link exists");
            await Dispatcher.UIThread.InvokeAsync(() => link.Text = "https://example.test/messenger/themes/preview");
            await Until(() => copy.IsEnabled, "An HTTPS theme link cannot be copied");
            await Dispatcher.UIThread.InvokeAsync(link.Clear);
            await Until(() => !copy.IsEnabled, "Clearing theme link did not disable copy");
            await Dispatcher.UIThread.InvokeAsync(() => appearance.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd());
            await Task.Delay(150);
            await Shot(appearance, $"audit-sharing-{suffix}-360");
            await Dispatcher.UIThread.InvokeAsync(() => appearance.Close());
        }
        await Dispatcher.UIThread.InvokeAsync(() => { Resize(window, 1180); window.Height = 780; ThemeSettings.Apply(ThemeSettings.Presets[0]); });
        Console.WriteLine("PASS compact screen matrix: authentication, five dialogs, conversation, appearance and sharing in light/dark");
    }
}
