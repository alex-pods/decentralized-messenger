using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MessengerDesktop.SelfHosting;

namespace MessengerDesktop.Views.Dialogs;

internal sealed class SelfHostingWindow : Window
{
    readonly StackPanel _fields = new() { Spacing = 8 };
    readonly TextBox _host = new() { Watermark = "user@host или SSH-алиас" };
    readonly TextBox _sshPort = new() { Text = "22" };
    readonly TextBox _key = new() { Watermark = "Путь к приватному ключу" };
    readonly TextBox _secret = new() { PasswordChar = '●' };
    readonly ComboBox _auth = new() { ItemsSource = new[] { "SSH config / агент", "Приватный ключ", "Пароль SSH" }, SelectedIndex = 0 };
    readonly TextBox _name = new() { Text = "my-server" };
    readonly TextBox _publicHost = new() { Watermark = "Как в адресе SSH" };
    readonly CheckBox _sudo = new() { Content = "Использовать sudo без пароля" };
    readonly Button _deploy = new() { Content = "Развернуть", Classes = { "primary" } };
    readonly Button _register = new() { Content = "Создать аккаунт", Classes = { "primary" }, IsVisible = false };
    readonly Button _copy = new() { Content = "Скопировать адрес", Classes = { "secondaryAction" }, IsVisible = false };
    readonly SelectableTextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Classes = { "secondary" } };
    string? _fingerprint;
    string? _publishedAddress;
    bool _busy;

    internal SelfHostingWindow()
    {
        Title = "Свой сервер";
        Width = 480;
        Height = 670;
        MinWidth = 340;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Bind(BackgroundProperty, new DynamicResourceExtension("RaisedBrush"));
        Add("SSH-сервер", _host);
        Add("Порт SSH", _sshPort);
        Add("Вход", _auth);
        var choose = new Button { Content = "Выбрать файл…", Classes = { "secondaryAction" } };
        choose.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Приватный SSH-ключ" });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) _key.Text = path;
        };
        var keyFields = new StackPanel { Spacing = 5, Children = { _key, choose } };
        _fields.Children.Add(keyFields);
        _fields.Children.Add(_secret);
        _auth.SelectionChanged += (_, _) => UpdateAuth();
        UpdateAuth();
        _fields.Children.Add(_sudo);
        Add("Имя инстанса", _name);
        Add("Публичный IP или домен", _publicHost);
        _fields.Children.Add(new TextBlock
        {
            Text = "Для HTTPS откройте порты 80 и 443. На Ubuntu и Debian Docker установится автоматически.",
            Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap
        });
        foreach (var input in new[] { _host, _sshPort, _key, _secret, _name, _publicHost })
            input.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) InvalidateCheck(); };
        _auth.SelectionChanged += (_, _) => InvalidateCheck();
        _sudo.IsCheckedChanged += (_, _) => InvalidateCheck();
        _deploy.Click += async (_, _) => await Run();
        _register.Click += (_, _) => Close(_publishedAddress);
        _copy.Click += async (_, _) =>
        {
            if (Clipboard is { } clipboard && _publishedAddress is { } address)
                await clipboard.SetTextAsync(address);
        };
        Closing += (_, e) => e.Cancel = _busy;
        Closed += (_, _) => _secret.Clear();
        foreach (var button in new[] { _deploy, _register, _copy }) button.Margin = new Thickness(0, 0, 8, 4);
        var actions = new WrapPanel { Children = { _deploy, _register, _copy } };
        var feedback = new ScrollViewer
        {
            MaxHeight = 95, Content = _status,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var footer = new StackPanel { Spacing = 10, Children = { feedback, actions } };
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(21), Children = { footer, new ScrollViewer
            {
                Classes = { "dialogScroll" }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = _fields, Margin = new Thickness(0, 0, 0, 12)
            } }
        };

        void UpdateAuth()
        {
            keyFields.IsVisible = _auth.SelectedIndex == 1;
            _secret.IsVisible = _auth.SelectedIndex != 0;
            _secret.Watermark = keyFields.IsVisible ? "Парольная фраза (если есть)" : "Пароль SSH";
            _secret.Clear();
        }
    }

    void Add(string label, Control field)
    {
        Avalonia.Automation.AutomationProperties.SetName(field, label);
        _fields.Children.Add(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label, Classes = { "field" } }, field } });
    }

    void InvalidateCheck()
    {
        if (_busy) return;
        _status.Text = "";
    }

    DeployTarget Target()
    {
        if (!int.TryParse(_sshPort.Text, out var sshPort))
            throw new ArgumentException("Введите порт SSH.");
        var host = _host.Text?.Trim() ?? "";
        var publicHost = string.IsNullOrWhiteSpace(_publicHost.Text) ? host.Split('@')[^1] : _publicHost.Text.Trim();
        var key = _auth.SelectedIndex == 1 ? _key.Text?.Trim() : null;
        if (_auth.SelectedIndex == 1 && (string.IsNullOrWhiteSpace(key) || !File.Exists(key)))
            throw new ArgumentException("Выберите файл приватного ключа.");
        var secret = _auth.SelectedIndex == 0 ? "" : _secret.Text ?? "";
        var mode = _auth.SelectedIndex == 2 ? "password" : secret.Length > 0 ? "passphrase" : null;
        return new(host, sshPort, key, mode, secret, _name.Text?.Trim() ?? "",
            publicHost.ToLowerInvariant(), _sudo.IsChecked == true);
    }

    async Task Run()
    {
        _busy = true;
        _fields.IsEnabled = _deploy.IsEnabled = false;
        _status.Text = _fingerprint != null
            ? "Проверяем HTTPS…" : "Проверяем SSH и Docker, затем запускаем бэкенд…";
        try
        {
            if (_fingerprint == null)
            {
                var target = Target();
                var result = await DeployTool.Run(target);
                _fingerprint = result.TryGetProperty("fingerprint", out var fingerprint) ? fingerprint.GetString() : null;
                if (_fingerprint == null)
                    throw new InvalidOperationException("Контейнер запущен, но утилита не получила ключ бэкенда.");
                _publishedAddress = target.Address;
                _secret.Clear();
                _deploy.Content = "Проверить HTTPS";
            }
            _status.Text = "Ожидаем сертификат HTTPS…";
            await WaitForHttps(_publishedAddress!, _fingerprint);
            _status.Text = _publishedAddress;
            _deploy.IsVisible = false;
            _register.IsVisible = _copy.IsVisible = true;
        }
        catch (Exception ex)
        {
            _status.Text = ex is System.ComponentModel.Win32Exception
                ? "Не удалось запустить Python. Установите Python 3 и добавьте его в PATH."
                : ex.Message;
            _deploy.IsEnabled = true;
        }
        finally
        {
            _busy = false;
            _fields.IsEnabled = _fingerprint == null;
            if (_fingerprint == null) _deploy.IsEnabled = true;
        }
    }

    static async Task WaitForHttps(string address, string fingerprint)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            while (true)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    await DeployTool.VerifyApi(address, fingerprint, attempt.Token);
                    return;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == null || (int)ex.StatusCode.Value >= 500) { }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException("HTTPS пока недоступен. Проверьте публичный адрес и доступность портов 80 и 443, затем повторите проверку.");
        }
    }
}
