using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Messenger.SecretChats;
using MessengerDesktop.Appearance;
using MessengerDesktop.SecretChats;
using MessengerDesktop.Settings;
using MessengerDesktop.Views;

namespace MessengerDesktop;

public static partial class Preview
{
    const string SecretOfflineText = "Встречаемся в субботу в полдень у входа в парк.";
    const string SecretReplyText = "Договорились. Возьму термос и что-нибудь к чаю.";

    static async Task AuditSecretChats(Window aliceWindow)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var aliceLogin = "scalice" + suffix;
        var bobLogin = "scbob" + suffix;
        ThemeSettings.Apply(ThemeSettings.Presets[1]);
        Expect(SecretCrypto.Available != null, "Native Secret Chat library was not included");
        using var aliceApi = new MessengerClient(Server!);
        using var bobApi = new MessengerClient(Server!);
        using var otherApi = new MessengerClient(Server!);
        await aliceApi.Register(aliceLogin, password);
        await bobApi.Register(bobLogin, password);
        await aliceApi.Login(aliceLogin, password);
        await bobApi.Login(bobLogin, password);
        await otherApi.Login(bobLogin, password);
        await aliceApi.UpdateProfile("Алиса", null);
        await bobApi.UpdateProfile("Боб", null);
        var aliceMe = await aliceApi.GetMe();
        var bobMe = await bobApi.GetMe();
        var otherMe = await otherApi.GetMe();
        Expect(aliceMe.Id != bobMe.Id && otherMe.Id == bobMe.Id, "Third installation must use the recipient account");
        var bobWindow = new MainWindow { Width = 1040, Height = 680 };
        var otherWindow = new MainWindow { Width = 980, Height = 640 };
        var alice = Open(aliceWindow, aliceApi, aliceMe, "alice");
        var bob = Open(bobWindow, bobApi, bobMe, "bob");
        var other = Open(otherWindow, otherApi, otherMe, "bob-other");
        bobWindow.Show();
        otherWindow.Show();
        await Until(() => alice.Secrets != null && bob.Secrets != null && other.Secrets != null, "Three Desktop installations did not register");
        var aliceSecrets = alice.Secrets!;
        var bobSecrets = bob.Secrets!;
        var otherSecrets = other.Secrets!;
        Expect(new[] { aliceSecrets.DeviceId, bobSecrets.DeviceId, otherSecrets.DeviceId }.Distinct().Count() == 3,
            "The vault paths did not yield three separate device identities");
        Expect((await aliceSecrets.List(default)).Count == 0 && (await bobSecrets.List(default)).Count == 0,
            "A chat was created without opening the explicit invitation flow");

        alice.NavigateWorkspace(WorkspacePage.Contact, bobMe.Id);
        await Click(aliceWindow, "StartSecretChat");
        await Until(() => aliceWindow.GetVisualDescendants().OfType<RadioButton>().Count(radio => radio.IsEffectivelyVisible) == 2,
            "The invitation picker did not distinguish the recipient's two installations");
        Expect(Visible<Button>(aliceWindow, "SendSecretInvite")?.IsEnabled == false,
            "The invitation could be sent before choosing a recipient installation");
        await Shot(aliceWindow, "01-secret-choose-installation-dark");
        aliceWindow.GetVisualDescendants().OfType<RadioButton>().Single(radio => Equals(radio.Content, bobSecrets.DeviceLabel)).IsChecked = true;
        await Click(aliceWindow, "SendSecretInvite");
        await Until(() => alice.Workspace?.Page == WorkspacePage.SecretRoom && Visible<Button>(bobWindow, "SecretChatsLink") != null,
            "The selected installation did not receive the invitation");
        var roomId = alice.Workspace!.UserId!;
        Expect((await otherSecrets.List(default)).Count == 0 && Visible<Button>(otherWindow, "SecretChatsLink") == null,
            "An invitation leaked to a different installation of the same account");

        var inbox = Visible<Button>(bobWindow, "SecretChatsLink")!;
        inbox.Focus();
        PressKey(inbox, Key.Enter);
        await Click(bobWindow, "OpenSecretRoom");
        await Until(() => Visible<Button>(bobWindow, "AcceptSecretChat") != null, "Invitation accept was missing");
        Expect(Visible<TextBox>(aliceWindow, "SecretComposer") == null && Visible<TextBox>(bobWindow, "SecretComposer") == null,
            "The composer was enabled before acceptance");
        await Shot(bobWindow, "02-secret-invitation-dark");
        await Click(bobWindow, "AcceptSecretChat");
        await Until(() => Verification(aliceWindow) != null && Verification(bobWindow) != null, "The paired confirmation codes did not appear");
        var code = Verification(aliceWindow);
        Expect(code == Verification(bobWindow) && code?.Split(' ').Length == 6, "The two devices derived different codes");
        ThemeSettings.Apply(ThemeSettings.Presets[0]);
        Resize(bobWindow, 360);
        bobWindow.Height = bobWindow.MinHeight;
        await Shot(bobWindow, "03-secret-verify-light-narrow");
        await Click(aliceWindow, "VerifySecretChat");
        await Until(() => aliceSecrets.Cached(roomId)?.Remote.InitiatorConfirmed == true &&
            bobSecrets.Cached(roomId)?.Remote.InitiatorConfirmed == true, "First confirmation did not propagate");
        Expect(Visible<TextBox>(aliceWindow, "SecretComposer") == null && Visible<TextBox>(bobWindow, "SecretComposer") == null,
            "Only one device confirmed and sending was already opened");
        await Click(bobWindow, "VerifySecretChat");
        try
        {
            await Until(() => Visible<TextBox>(aliceWindow, "SecretComposer") != null && Visible<TextBox>(bobWindow, "SecretComposer") != null,
                "Confirming on both devices did not unlock the chat");
        }
        catch (Exception ex)
        {
            throw new Exception($"Confirmation: Alice {State(aliceSecrets, aliceWindow)}, Bob {State(bobSecrets, bobWindow)}", ex);
        }
        Console.WriteLine("PASS Desktop invite: explicit device selection, explicit acceptance, equal code and mutual confirmation");

        bob.ReleaseResources();
        bobWindow.Close();
        await bobSecrets.Stop();
        await SendSecretTextWithKeyboard(aliceWindow, SecretOfflineText, SendMode.Enter);
        await Until(() => aliceSecrets.Cached(roomId)?.Messages.SingleOrDefault()?.Text == SecretOfflineText,
            "Sending with the recipient Desktop closed did not complete");
        Expect(Visible<Button>(otherWindow, "SecretChatsLink") == null && (await otherSecrets.List(default)).Count == 0 &&
            (await otherApi.GetChats()).All(chat => chat.Id != roomId), "The secret chat leaked to the ordinary or third-installation chat list");

        using var bobReturnApi = new MessengerClient(Server!, bobApi.Token, expectedFingerprint: aliceApi.ServerFingerprint);
        var bobReturnMe = await bobReturnApi.GetMe();
        var bobReturnWindow = new MainWindow { Width = 1040, Height = 680 };
        var bobReturn = Open(bobReturnWindow, bobReturnApi, bobReturnMe, "bob");
        bobReturnWindow.Show();
        await Until(() => bobReturn.Secrets?.Rooms.Any(room => room.Id == roomId) == true, "The original Desktop vault did not reopen");
        var restored = bobReturn.Secrets!;
        Expect(restored.DeviceId == bobSecrets.DeviceId, "Reopening created a new installation instead of restoring the device key");
        bobReturn.NavigateWorkspace(WorkspacePage.SecretRoom, roomId);
        await Until(() => ContainsText(bobReturnWindow, SecretOfflineText), "The restored recipient Desktop did not decrypt the offline message");
        await SendSecretTextWithKeyboard(bobReturnWindow, SecretReplyText, SendMode.CtrlEnter);
        await Until(() => ContainsText(aliceWindow, SecretReplyText), "The first Desktop did not decrypt the reply");
        await Shot(bobReturnWindow, "04-secret-offline-delivered-light");
        ThemeSettings.Apply(ThemeSettings.Presets[1]);
        await Shot(bobReturnWindow, "05-secret-offline-delivered-dark");
        await Shot(otherWindow, "06-third-installation-dark");
        Resize(bobReturnWindow, 360);
        await Shot(bobReturnWindow, "07-secret-conversation-dark-narrow");
        Expect(restored.Cached(roomId)?.Messages.Length == 2 && aliceSecrets.Cached(roomId)?.Messages.Length == 2,
            "A message was duplicated or displayed incompletely");
        await restored.Sync(roomId, default);
        await aliceSecrets.Sync(roomId, default);
        Console.WriteLine("PASS Desktop offline delivery: recipient closed, reopened with existing keys, decrypted the message and replied");

        other.ReleaseResources();
        otherWindow.Close();
        await otherSecrets.Stop();
        using var probe = new MessengerClient(Server!, otherApi.Token, expectedFingerprint: aliceApi.ServerFingerprint);
        using var proofVault = new SecretVault(InstallationPath("bob-other"), aliceApi.ServerFingerprint!, bobMe.Id, SecretCrypto.Available!);
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(Convert.FromBase64String(proofVault.State.AuthPrivateKey), out _);
        var denied = await CreateProbe(otherSecrets.DeviceId, "read", new SecretRead(roomId, 0));
        await RequireStatus(denied, 404);
        await RequireStatus(denied, 401);
        await RequireStatus(await CreateProbe(bobSecrets.DeviceId, "list", new { }), 401);
        Console.WriteLine("PASS third Desktop: same account has no invite or chat, known ID returns 404, proof replay and device impersonation return 401");

        bobReturn.ReleaseResources();
        await restored.Stop();
        bobReturnWindow.Close();
        alice.ReleaseResources();
        await aliceSecrets.Stop();
        aliceWindow.Close();

        async Task<SecretRequest> CreateProbe(string deviceId, string operation, object payload)
        {
            var nonce = await probe.Send<SecretChallenge>(HttpMethod.Post, "secret/challenge", null, default)
                ?? throw new Exception("Probe challenge missing");
            var content = JsonSerializer.Serialize(payload, SecretChatWire.Json);
            var sig = signer.SignData(SecretChatWire.RequestProof(probe.ServerFingerprint!, bobMe.Id, deviceId,
                nonce.Nonce, operation, content), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return new(deviceId, nonce.Nonce, operation, content, Convert.ToBase64String(sig));
        }

        async Task RequireStatus(SecretRequest request, int status)
        {
            try { await probe.Send<object>(HttpMethod.Post, "secret/request", request, default); }
            catch (ApiException ex) when (ex.Status == status) { return; }
            throw new Exception($"Expected secret-room access status {status}");
        }

        string State(SecretChatClient client, Window window)
        {
            var state = client.Cached(roomId);
            return $"active={state?.Remote.Active}, session={state?.Session != null}, rejected={state?.RejectedPacket}, " +
                $"cursor={state?.After}, error={Visible<TextBlock>(window, "SecretChatError")?.Text}";
        }
    }

    static ShellViewModel Open(Window window, MessengerClient api, ProfileDto profile, string installation)
    {
        var nav = new Navigator(window) { SecretVaultPath = InstallationPath(installation) };
        var shell = new ShellViewModel(nav, api, profile);
        nav.Go(shell);
        return shell;
    }

    static string InstallationPath(string installation) => Path.Combine(OutDir, "installations", installation);

    static T? Visible<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible);

    static async Task Click(Window window, string name)
    {
        await Until(() => Visible<Button>(window, name)?.IsEnabled == true, $"The action {name} did not become available");
        Visible<Button>(window, name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static string? Verification(Window window) => Visible<SelectableTextBlock>(window, "SecretVerificationCode")?.Text;

    static bool ContainsText(Window window, string text) => window.GetVisualDescendants().OfType<SelectableTextBlock>()
        .Any(block => block.IsEffectivelyVisible && block.Text == text);

    static async Task SendSecretTextWithKeyboard(Window window, string text, SendMode mode)
    {
        var composer = Visible<TextBox>(window, "SecretComposer") ?? throw new Exception("Secret composer is missing");
        AppPreferences.Update(preferences => preferences with { SendMode = mode });
        composer.Focus();
        composer.Text = text;
        await Until(() => Visible<Button>(window, "SendSecretText")?.IsEnabled == true, "Secret draft could not be sent");
        composer.CaretIndex = text.Length;
        PressKey(composer, Key.Enter, mode == SendMode.Enter ? KeyModifiers.Shift : KeyModifiers.None);
        Expect(composer.Text?.Contains('\n') == true, $"The newline shortcut did not insert a line break in {mode} mode");
        composer.Text = text;
        composer.CaretIndex = text.Length;
        var modifiers = mode == SendMode.Enter ? KeyModifiers.None : KeyModifiers.Control;
        var presenter = composer.GetVisualDescendants().OfType<TextPresenter>().Single();
        presenter.PreeditText = "未確定";
        Expect(!PressSecretSendKey(), "The secret composer intercepted Enter during IME composition");
        presenter.PreeditText = null;
        composer.Text = text;
        Expect(PressSecretSendKey(), $"The secret composer did not intercept the send shortcut in {mode} mode");
        await Until(() => string.IsNullOrEmpty(composer.Text), $"The secret composer did not send in {mode} mode");
        Console.WriteLine($"PASS secret composer: {mode} send, newline and IME handling");

        bool PressSecretSendKey()
        {
            var key = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = modifiers
            };
            // TextBox can mark the event handled when it inserts a line break.
            composer.RaiseEvent(key);
            return key.Handled && composer.Text?.Contains('\n') != true;
        }
    }
}
