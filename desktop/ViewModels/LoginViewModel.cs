using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

public partial class LoginViewModel : ObservableObject
{
    static readonly Regex LoginRe = new(@"^[A-Za-z0-9_.\-]{3,16}$", RegexOptions.CultureInvariant);

    private readonly AccountManager _accounts;
    private readonly ShellViewModel? _returnShell;
    private StoredAccount? _savedAccount;
    private SessionStore.Saved? _legacySaved;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ServerAddress))]
    private string _server = "http://127.0.0.1:5080/messenger";
    [ObservableProperty] private string _login = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _loginError;
    [ObservableProperty] private string? _passwordError;
    [ObservableProperty] private string? _connectionError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AuthAction))]
    private bool _busy;
    [ObservableProperty] private bool _showConnection;

    public LoginViewModel(
        Navigator nav,
        string? server = null,
        string? error = null,
        AccountManager? accounts = null,
        bool adding = false,
        ShellViewModel? returnShell = null,
        string? login = null,
        StoredAccount? savedAccount = null,
        SessionStore.Saved? legacySaved = null)
    {
        _accounts = accounts ?? (nav.Accounts ??= new AccountManager(nav));
        _returnShell = returnShell;
        _savedAccount = savedAccount;
        _legacySaved = legacySaved;
        ShowConnection = error != null && (savedAccount is { NeedsLogin: false } || legacySaved != null);
        if (!string.IsNullOrWhiteSpace(server)) Server = server;
        if (!string.IsNullOrWhiteSpace(login)) Login = login;
        IsAdding = adding;
        Error = error;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AuthTitle))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private bool _isAdding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AuthTitle))]
    [NotifyPropertyChangedFor(nameof(AuthAction))]
    [NotifyPropertyChangedFor(nameof(ModePrompt))]
    [NotifyPropertyChangedFor(nameof(ModeAction))]
    private bool _isRegistration;

    public string AuthTitle => _savedAccount != null ? "Повторный вход" : IsRegistration
        ? IsAdding ? "Регистрация аккаунта" : "Новый аккаунт"
        : IsAdding ? "Добавить аккаунт" : "Вход";
    public bool CanCancel => IsAdding || _returnShell is not null;
    public bool CanSwitchMode => _savedAccount == null;
    public bool IsReauthentication => _savedAccount != null;
    public string ServerAddress => Uri.TryCreate(Server?.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
        ? uri.Authority + (uri.AbsolutePath == "/" ? "" : uri.AbsolutePath.TrimEnd('/'))
        : "Укажите адрес сервера";
    public string AuthAction => Busy ? "Подождите…" : IsRegistration ? "Создать аккаунт" : "Войти";
    public string ModePrompt => IsRegistration ? "Уже есть аккаунт?" : "Нет аккаунта?";
    public string ModeAction => IsRegistration ? "Войти" : "Создать аккаунт";
    public bool CanRestoreSaved => _savedAccount is { NeedsLogin: false } || _legacySaved is { Token.Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanSwitchMode))]
    void SwitchMode()
    {
        if (Busy) return;
        IsRegistration = !IsRegistration;
        Error = LoginError = PasswordError = null;
    }
    [RelayCommand] Task Submit() => Auth(IsRegistration);

    [RelayCommand]
    Task SignIn() => Auth(register: false);

    [RelayCommand]
    Task SignUp() => Auth(register: true);

    [RelayCommand]
    void ToggleConnection() => ShowConnection = !ShowConnection;
    [RelayCommand]
    void Cancel() => _accounts.CancelLogin(_returnShell, Server);

    [RelayCommand]
    internal async Task RestoreSaved()
    {
        if (Busy || !CanRestoreSaved) return;
        Busy = true;
        Error = null;
        ConnectionError = null;
        MessengerClient? api = null;
        try
        {
            var saved = _savedAccount;
            var session = _legacySaved ?? new SessionStore.Saved
            {
                Server = saved!.Server, Token = saved.Token, ServerFingerprint = saved.ServerFingerprint
            };
            api = SessionStore.ConnectSaved(session, Server ?? "");
            var me = saved == null ? await api.GetMe() : await AccountManager.ReadAccountProfile(api, saved);
            await _accounts.CompleteLoginAsync(api, me, _returnShell, saved, session.Server);
            api = null;
        }
        catch (ApiException ex) when (ex.Status == 401)
        {
            if (_savedAccount is { } expired)
                _savedAccount = AccountStore.MarkNeedsLogin(expired.Identity) ?? expired with { NeedsLogin = true };
            else if (_legacySaved != null)
                _legacySaved.Token = "";
            OnPropertyChanged(nameof(CanRestoreSaved));
            Error = "Сессия завершена. Войдите снова.";
        }
        catch (Exception ex)
        {
            ShowConnection = true;
            ConnectionError = Friendly(ex);
        }
        finally
        {
            api?.Dispose();
            Busy = false;
        }
    }

    async Task Auth(bool register)
    {
        if (Busy) return;
        Error = null;
        ConnectionError = null;
        LoginError = PasswordError = null;
        var login = Login?.Trim() ?? "";
        var server = Server ?? "";
        try { MessengerClient.NormalizeServerAddress(server); }
        catch (ServerIdentityException ex)
        {
            ShowConnection = true;
            ConnectionError = Friendly(ex);
            return;
        }
        var password = Password ?? "";
        if (!LoginRe.IsMatch(login))
        {
            LoginError = "От 3 до 16 символов: латинские буквы, цифры, _ . -";
            return;
        }
        if (password.Length < 8)
        {
            PasswordError = "Минимум 8 символов";
            return;
        }
        if (password.Length > 1024)
        {
            PasswordError = "Максимум 1024 символа";
            return;
        }
        if (register && _savedAccount != null)
        {
            Error = "Откройте «Добавить аккаунт», чтобы зарегистрировать новый аккаунт.";
            return;
        }
        if (register && IsAdding)
        {
            try
            {
                if (AccountManager.HasReachedAccountLimit(_accounts.Accounts.Count))
                {
                    Error = $"Можно добавить не более {AccountStore.MaxAccounts} аккаунтов";
                    return;
                }
            }
            catch (Exception ex)
            {
                Error = "Не удалось проверить список аккаунтов: " + ex.Message;
                return;
            }
        }

        Busy = true;
        Error = null;
        MessengerClient? api = null;
        try
        {
            var expected = _savedAccount?.ServerFingerprint ?? (_legacySaved == null ? null : SessionStore.GetFingerprint(_legacySaved));
            api = new MessengerClient(server, expectedFingerprint: expected);
            if (register)
                await api.Register(login, password);
            await api.Login(login, password);
            var me = _savedAccount == null ? await api.GetMe() : await AccountManager.ReadAccountProfile(api, _savedAccount);
            await _accounts.CompleteLoginAsync(api, me, _returnShell, _savedAccount, _legacySaved?.Server);
            api = null;
        }
        catch (Exception ex)
        {
            if (ex is ServerIdentityException or HttpRequestException or TaskCanceledException)
            {
                ShowConnection = true;
                ConnectionError = Friendly(ex);
            }
            else if (ex is ApiException { Code: "login_taken" }) LoginError = "Этот логин уже занят";
            else if (ex is ApiException { Status: 401 }) Error = "Неверный логин или пароль";
            else Error = Friendly(ex);
        }
        finally { api?.Dispose(); Busy = false; }
    }

    partial void OnServerChanged(string value) => ConnectionError = null;
    partial void OnLoginChanged(string value) => LoginError = null;
    partial void OnPasswordChanged(string value) => PasswordError = null;

    /// <summary>Текст для UI: у ApiException берём русский error; машинный code — в ApiException.Code.</summary>
    public static string Friendly(Exception ex) => ex switch
    {
        ApiException a => string.IsNullOrWhiteSpace(a.Message) ? (a.Code ?? "Ошибка") : a.Message,
        HttpRequestException => "Нет соединения с сервером",
        TaskCanceledException => "Сервер не ответил",
        _ => ex.Message
    };
}
