using Avalonia.Controls;
using Avalonia.Threading;

namespace MessengerDesktop.Views.Dialogs;

public partial class ReplicationWindow : Window
{
    private const string Route = "replication/admin";
    private sealed record SyncState(string State, DateTimeOffset? LastSuccessUtc, string? Error, int Files, int Downloaded);
    private sealed record Node(Guid Revision, string Role, string? Source, int Interval, SyncState Status);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly CancellationTokenSource _close = new();
    private MessengerClient? _client;
    private Node? _node;
    private string[] _roles = [];
    private bool _busy;
    private bool _online;
    private bool _connectionProblem;

    public ReplicationWindow() : this("") { }

    internal ReplicationWindow(string address)
    {
        InitializeComponent();
        Address.Text = address;
        Connect.Click += async (_, _) => await Run(async () =>
        {
            var key = AdminKey.Text?.Trim() ?? "";
            if (key.Length < 32 || key.Any(c => c < 33 || c > 126))
                throw new ArgumentException("Введите ключ администратора сервера.");
            _client?.Dispose();
            _client = new MessengerClient(Address.Text ?? "", key);
            await LoadNode();
            AdminKey.Clear();
            _timer.Start();
        });
        Refresh.Click += async (_, _) => await Run(LoadNode);
        Disconnect.Click += (_, _) =>
        {
            _timer.Stop();
            _client?.Dispose();
            _client = null;
            _node = null;
            Credentials.IsVisible = true;
            Dashboard.IsVisible = Disconnect.IsVisible = false;
            ShowMessage();
            AdminKey.Focus();
        };
        Mode.SelectionChanged += (_, _) => UpdateEditor();
        Source.TextChanged += (_, _) => UpdateEditor();
        Interval.TextChanged += (_, _) => UpdateEditor();
        Apply.Click += async (_, _) => await Run(() => Save(false));
        Promote.Click += async (_, _) => await Run(() => Save(true));
        _timer.Tick += async (_, _) => await Run(LoadNode, silent: true);
        Closed += (_, _) =>
        {
            _timer.Stop();
            _close.Cancel();
            _client?.Dispose();
            _client = null;
            AdminKey.Clear();
        };
    }

    private static string TitleFor(string role) => role switch
    {
        "primary" => "Основной сервер",
        "replica" => "Реплика",
        "setup" => "Новый узел",
        _ => "Одиночный сервер"
    };

    private string? SelectedRole => Mode.SelectedIndex >= 0 && Mode.SelectedIndex < _roles.Length
        ? _roles[Mode.SelectedIndex] : null;

    private async Task LoadNode()
    {
        var node = await ReadNode();
        Display(node);
    }

    private async Task<Node> ReadNode()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_close.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var node = await _client!.Send<Node>(HttpMethod.Get, Route, null, timeout.Token);
        if (node?.Status == null || node.Revision == Guid.Empty ||
            node.Role is not ("setup" or "standalone" or "primary" or "replica"))
            throw new InvalidDataException();
        return node;
    }

    private void Display(Node node)
    {
        var changed = _node?.Revision != node.Revision;
        _node = node;
        _online = true;
        Credentials.IsVisible = false;
        Disconnect.IsVisible = Dashboard.IsVisible = true;
        Endpoint.Text = _client!.ServerBase;
        RoleLabel.Text = TitleFor(node.Role);
        var s = node.Status;
        StateLabel.Text = s.State switch
        {
            "ready" => "Копия готова",
            "waiting" => "Ожидание первой копии",
            "syncing" => "Синхронизация…",
            "retrying" => "Повторное подключение",
            "setup" => "Выберите режим работы",
            "primary" => "Принимает подключения реплик",
            _ => "Репликация выключена"
        };
        Stats.IsVisible = Promotion.IsVisible = node.Role == "replica";
        LastCopy.Text = s.LastSuccessUtc is { } date
            ? $"Последняя копия · {date.ToLocalTime():dd.MM.yyyy HH:mm:ss}" : "Полной копии пока нет";
        Media.Text = $"Файлов в копии · {s.Files}     Загружено за цикл · {s.Downloaded}";
        Reason.IsVisible = s.Error != null;
        Reason.Text = s.Error switch
        {
            "HTTP 401" => "Основной сервер отклонил токен репликации.",
            "HTTP 404" => "Снимок или файл недоступен. Узел повторит попытку.",
            "Key, identity or checksum mismatch" => "Проверьте ключи обоих серверов и целостность данных.",
            null => null,
            _ => "Не удалось обновить копию. Проверьте основной сервер и соединение."
        };
        if (changed)
        {
            _roles = node.Role switch
            {
                "setup" => ["replica", "primary", "standalone"],
                "replica" => ["replica"],
                _ => ["standalone", "primary"]
            };
            RolePicker.IsVisible = node.Role != "replica";
            Mode.ItemsSource = _roles.Select(TitleFor).ToArray();
            Mode.SelectedIndex = Math.Max(0, Array.IndexOf(_roles, node.Role));
            Source.Text = node.Source ?? "";
            Interval.Text = node.Interval.ToString();
        }
        UpdateEditor();
    }

    private void UpdateEditor()
    {
        if (_node == null) return;
        var replica = SelectedRole == "replica";
        ReplicaFields.IsVisible = replica;
        Hint.Text = SelectedRole switch
        {
            "replica" => "Узел получает копии базы и файлов. При смене настроек он перезапустится.",
            "primary" => "Сервер продолжит обслуживать чаты и разрешит репликам получать копии.",
            _ => "Обычные чаты продолжат работать. Раздача снимков будет отключена."
        };
        var valid = int.TryParse(Interval.Text, out var seconds) && seconds is >= 1 and <= 86400;
        var source = Source.Text?.Trim().TrimEnd('/');
        Apply.IsEnabled = _online && SelectedRole != null && (!replica || (valid && !string.IsNullOrWhiteSpace(source)))
            && (SelectedRole != _node.Role || replica && (source != _node.Source || seconds != _node.Interval));
        Promote.IsEnabled = _online && _node.Role == "replica" && _node.Status.LastSuccessUtc != null;
    }

    private async Task Save(bool promote)
    {
        var node = _node!;
        var role = promote ? "primary" : SelectedRole!;
        var source = role == "replica" ? MessengerClient.NormalizeServerAddress(Source.Text ?? "") : null;
        var interval = role == "replica" ? int.Parse(Interval.Text!) : 30;
        if (promote && !await ConfirmAction.Show(this, "Сделать узел основным?",
            $"Последняя копия от {node.Status.LastSuccessUtc?.ToLocalTime():dd.MM.yyyy HH:mm:ss}. " +
            "Подтвердите, что прежний основной сервер остановлен и не запустится автоматически. " +
            "После переключения направьте клиентов на этот узел.", "Переключить")) return;
        ShowMessage("Сохраняем настройки…");
        await _client!.Send(HttpMethod.Post, promote ? Route + "/promote" : Route,
            new { revision = node.Revision, role, source, interval, previousStopped = promote }, _close.Token);
        ShowMessage("Сервер перезапускается…");
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(500, _close.Token);
            try
            {
                var next = await ReadNode();
                if (next.Revision == node.Revision) continue;
                Display(next);
                ShowMessage(next.Role == role ? "Настройки применены." : "Режим изменён другим администратором.");
                return;
            }
            catch (HttpRequestException) { }
        }
        throw new TimeoutException();
    }

    private async Task Run(Func<Task> action, bool silent = false)
    {
        if (_busy || _close.IsCancellationRequested) return;
        _busy = true;
        if (!silent)
        {
            Credentials.IsEnabled = Dashboard.IsEnabled = false;
            ShowMessage("Подключение…");
        }
        Disconnect.IsEnabled = false;
        try
        {
            await action();
            if ((!silent && Notice.Text == "Подключение…") || (silent && _connectionProblem)) ShowMessage();
            _connectionProblem = false;
        }
        catch (Exception ex) when (!_close.IsCancellationRequested)
        {
            _connectionProblem = ex is HttpRequestException or OperationCanceledException or TimeoutException
                or InvalidDataException or ApiException { Status: 401 or 403 or 404 or >= 500 }
                || (ex is ServerIdentityException && (silent || _node == null));
            if (_connectionProblem)
                _online = false;
            if (!Dashboard.IsVisible)
            {
                _client?.Dispose();
                _client = null;
            }
            ShowMessage(ex switch
            {
                ApiException { Status: 401 or 403 } => "Проверьте ключ администратора и доступ к панели на этом сервере.",
                ApiException { Status: 404 } => "Управление репликацией на этом узле не включено.",
                ApiException { Status: 400 or 409 } or ServerIdentityException or ArgumentException => ex.Message,
                TimeoutException => "Настройки отправлены. Проверьте состояние сервера после перезапуска.",
                _ when Dashboard.IsVisible => "Узел недоступен. Повторяем подключение…",
                _ => "Не удалось подключиться. Проверьте адрес и доступность узла."
            }, error: true);
        }
        catch (Exception) when (_close.IsCancellationRequested) { }
        finally
        {
            _busy = false;
            Credentials.IsEnabled = Dashboard.IsEnabled = Disconnect.IsEnabled = true;
            UpdateEditor();
        }
    }

    private void ShowMessage(string? text = null, bool error = false)
    {
        Notice.IsVisible = !error && text != null;
        Notice.Text = error ? null : text;
        Problem.IsVisible = error;
        Problem.Text = error ? text : null;
    }
}
