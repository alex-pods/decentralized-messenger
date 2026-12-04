using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using MessengerDesktop.SecretChats;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    CancellationTokenSource? _secretUpdates;
    internal SecretChatClient? Secrets { get; private set; }
    public bool SecretChatsAvailable => Secrets != null;
    public bool HasSecretChats => Secrets?.Rooms.Count > 0;
    public string SecretDeviceName => Secrets?.DeviceLabel ?? "";

    void StartSecretChats()
    {
        if (SecretCrypto.Available == null) return;
        var updates = _secretUpdates = new();
        _ = UpdateSecrets(updates);
    }

    async Task UpdateSecrets(CancellationTokenSource updates)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
            do
            {
                try
                {
                    if (Secrets == null)
                    {
                        Secrets = await SecretChatClient.Connect(_api, CurrentUserId, _nav.SecretVaultPath, updates.Token);
                        if (Secrets == null) break;
                        if (updates.IsCancellationRequested) break;
                        OnPropertyChanged(nameof(SecretChatsAvailable));
                        OnPropertyChanged(nameof(SecretDeviceName));
                    }
                    var visible = HasSecretChats;
                    using var check = CancellationTokenSource.CreateLinkedTokenSource(updates.Token);
                    check.CancelAfter(TimeSpan.FromSeconds(6));
                    await Secrets.List(check.Token);
                    if (HasSecretChats != visible) OnPropertyChanged(nameof(HasSecretChats));
                }
                catch (Exception ex) when (ex is HttpRequestException or ApiException or IOException or
                    OperationCanceledException or CryptographicException or JsonException or UnauthorizedAccessException or
                    ServerIdentityException or ObjectDisposedException)
                {
                    if (updates.IsCancellationRequested) break;
                }
            }
            while (await timer.WaitForNextTickAsync(updates.Token));
        }
        catch (OperationCanceledException) when (updates.IsCancellationRequested) { }
        finally
        {
            Secrets?.Dispose();
            Secrets = null;
            _secretUpdates = null;
            updates.Dispose();
        }
    }

    internal void UpdateSecretSidebar() => OnPropertyChanged(nameof(HasSecretChats));

    [RelayCommand]
    void ShowSecretChats()
    {
        if (Secrets != null) NavigateWorkspace(WorkspacePage.SecretChats);
    }

    internal void OpenCreatedSecretChat(WorkspaceRoute source, string id)
    {
        if (ReferenceEquals(Workspace, source)) Workspace = new(WorkspacePage.SecretRoom, id);
        UpdateSecretSidebar();
    }
}
