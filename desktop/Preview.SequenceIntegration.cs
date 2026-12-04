using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MessengerDesktop.Appearance;
using MessengerDesktop.Views;
using SkiaSharp;

namespace MessengerDesktop;

public static partial class Preview
{
    const string IntegrationPhotoCaption = "Фото для просмотра на втором клиенте";

    static async Task AuditPhotoDelivery(Window window, ShellViewModel vm, MessengerClient bob,
        SequenceHistoryTransport transport, string chatId)
    {
        var senderShell = window.GetVisualDescendants().OfType<ShellView>().Single();
        var log = senderShell.FindControl<ListBox>("Log")!;
        var scroll = log.GetVisualDescendants().OfType<ScrollViewer>().First();
        var receiverWindow = new MainWindow { Width = 900, Height = 680 };
        var receiverNav = new Navigator(receiverWindow);
        using var receiverApi = new MessengerClient(bob.ServerBase, bob.Token, expectedFingerprint: bob.ServerFingerprint);
        var receiver = new ShellViewModel(receiverNav, receiverApi, await receiverApi.GetMe());
        receiverNav.Go(receiver);
        receiverWindow.Show();
        try
        {
            await Until(() => receiver.Status == "онлайн" && receiver.Chats.Any(c => c.Id == chatId),
                "Second Desktop did not connect");
            receiver.SelectedChat = receiver.Chats.Single(c => c.Id == chatId);
            await Until(() => receiver.Messages.Count == 50 && !receiver.IsOpeningChat,
                "Second Desktop did not load the conversation");

            var oldPin = vm.PinList.Single(pin => pin.Local);
            await OnUiAsync(() => vm.OpenPinFromListCommand.ExecuteAsync(oldPin));
            await Until(() => vm.SelectedMessage?.Id == oldPin.MessageId && PinPosition() != null,
                "Opening the old personal pin did not scroll it into view");
            var originalPosition = PinPosition()!.Value;
            var incoming = await receiverApi.SendMessage(chatId, "Новое сообщение во время просмотра истории");
            await Until(() => vm.Messages.Any(message => message.Id == incoming), "Second Desktop message did not arrive");
            await Dispatcher.UIThread.InvokeAsync(() => log.UpdateLayout(), DispatcherPriority.Background);
            Expect(PinPosition() is { } position && Math.Abs(position - originalPosition) < 3,
                "Incoming message moved the old pin out of its original position");
            await Shot(window, "integration-old-pin");
            var latest = senderShell.FindControl<Button>("LatestMessages")!;
            await Until(() => latest.IsEffectivelyVisible, "Jump to latest is hidden while reading old messages");
            latest.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Until(() => !latest.IsEffectivelyVisible && scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 3,
                "Jump to latest did not return to the bottom");
            Console.WriteLine("PASS two Desktop clients: old personal pin stays in place on incoming message");

            vm.Draft = IntegrationPhotoCaption;
            vm.OpenImageComposerCommand.Execute(null);
            var composer = vm.ImageComposer ?? throw new Exception("Photo composer was not opened");
            using var picture = new SKBitmap(960, 540);
            using var canvas = new SKCanvas(picture);
            canvas.Clear(new SKColor(30, 82, 115));
            using var paint = new SKPaint { Color = new SKColor(214, 174, 89), IsAntialias = true };
            canvas.DrawCircle(480, 270, 156, paint);
            using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
            var bytes = png.ToArray();
            await composer.AddPastedImage(bytes);
            Expect(composer.CanSend, "The photo could not be attached");
            transport.DropUploadResponse = true;
            await OnUiAsync(() => vm.SendImagesCommand.ExecuteAsync(null));
            Expect(!transport.DropUploadResponse && composer.CanSend && composer.Images.Count == 1 &&
                composer.Error != null && composer.SendLabel == "Повторить отправку" && vm.Draft == IntegrationPhotoCaption,
                "A lost upload response did not leave the sender a retryable draft");

            await Until(() => receiver.Messages.Any(message => message.Text == IntegrationPhotoCaption && message.Images.Count == 1),
                "Second Desktop did not receive the uploaded image");
            var received = receiver.Messages.Single(message => message.Text == IntegrationPhotoCaption);
            var attachment = received.Images.Single();
            Expect((await receiver.GetImageBytes(attachment, default)).SequenceEqual(bytes),
                "Second Desktop downloaded different image content");
            foreach (var (themeIndex, themeName, width) in new[] { (1, "dark", 1180), (0, "light", 360) })
            {
                ThemeSettings.Apply(ThemeSettings.Presets[themeIndex]);
                Resize(window, width);
                await Task.Delay(150);
                var button = window.GetVisualDescendants().OfType<Button>()
                    .Single(candidate => Equals(candidate.Content, composer.SendLabel) && candidate.IsEffectivelyVisible);
                var origin = button.TranslatePoint(default, window);
                Expect(button.IsEnabled && origin is { } point && point.X >= 0 && point.Y >= 0 &&
                    point.X + button.Bounds.Width <= window.Bounds.Width + 1 &&
                    point.Y + button.Bounds.Height <= window.Bounds.Height + 1, "Retry action is clipped");
                await Shot(window, $"integration-photo-retry-{themeName}-{width}");
            }
            Resize(window, 1180);
            ThemeSettings.Apply(ThemeSettings.Presets[1]);
            await OnUiAsync(() => vm.SendImagesCommand.ExecuteAsync(null));
            await Until(() => vm.ImageComposer == null && vm.Draft.Length == 0 &&
                vm.Messages.Any(message => message.Id == received.Id && message.Images.Count == 1),
                "Retry did not complete the original photo send");
            var stored = (await bob.GetMessages(chatId)).Single(message => message.Text == IntegrationPhotoCaption);
            Expect(stored.Id == received.Id && stored.Attachments?.Single().Id == attachment.Id &&
                receiver.Messages.Count(message => message.Text == IntegrationPhotoCaption) == 1,
                "Retry created another message or attachment");
            await Shot(receiverWindow, "integration-photo-received");
            Console.WriteLine("PASS two Desktop clients: lost upload response, retry in two themes, one received photo");

            double? PinPosition()
            {
                if (log.ContainerFromItem(vm.Messages.Single(item => item.Id == oldPin.MessageId)) is not Control item)
                    return null;
                var origin = item.TranslatePoint(default, scroll);
                return origin is { } top && top.Y < scroll.Viewport.Height && top.Y + item.Bounds.Height > 0
                    ? top.Y : null;
            }
        }
        finally
        {
            receiver.ReleaseResources();
            receiverWindow.Close();
        }
    }

    static async Task AuditAccountSwitch(Window window, ShellViewModel original, MessengerClient api, ProfileDto me,
        JsonElement data, string chatId, string oldPin)
    {
        using var spare = new MessengerClient(Server!, data.GetProperty("spare_token").GetString());
        var spareProfile = await spare.GetMe();
        Expect(spareProfile.Id == data.GetProperty("spare_id").GetString(), "Unexpected spare account");
        AccountStore.AddOrUpdate(Snapshot(spare, spareProfile));
        AccountStore.AddOrUpdate(Snapshot(api, me));
        var savedSpare = original.SavedAccounts.Single(account => account.UserId == spareProfile.Id);
        var savedOriginal = original.SavedAccounts.Single(account => account.UserId == me.Id);

        original.Draft = "Черновик первого аккаунта";
        await spare.Logout();
        await OnUiAsync(() => original.SwitchAccountCommand.ExecuteAsync(savedSpare));
        var reauth = window.DataContext as LoginViewModel ?? throw new Exception("No login screen for expired account");
        Expect(reauth.CanCancel && !reauth.CanSwitchMode && !reauth.ShowConnection && reauth.Login == savedSpare.Tag &&
            reauth.Error?.Contains("Войдите снова") == true, "Expired account did not explain how to recover");
        await Shot(window, "integration-account-expired");
        reauth.CancelCommand.Execute(null);
        Expect(ReferenceEquals(window.DataContext, original) && original.SelectedChat?.Id == chatId &&
            original.Draft == "Черновик первого аккаунта", "Cancelling reauthentication lost the original conversation");

        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var mode = theme.Dark ? "dark" : "light";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ThemeSettings.Apply(theme);
                Resize(window, 360);
                window.Height = window.MinHeight;
                original.NavigateWorkspace(WorkspacePage.Accounts);
            });
            await Until(() => window.GetVisualDescendants().OfType<Views.Dialogs.AccountsPage>().SingleOrDefault() is { } accountPage &&
                accountPage.IsEffectivelyVisible && window.ClientSize.Height <= window.MinHeight + 1 &&
                accountPage.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.Text == "Требуется вход" && text.IsEffectivelyVisible), "Expired account is missing from the compact accounts page");
            await Shot(window, $"integration-accounts-{mode}-short");
            var add = window.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Добавить аккаунт" && button.IsEffectivelyVisible);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Expect(add.IsEnabled && add.Focus(), "Add account is not a keyboard target");
                PressKey(add, Key.Enter);
            });
            await Until(() => window.DataContext is LoginViewModel { IsAdding: true, CanCancel: true },
                "Add account did not open a cancellable login form");
            Expect(original.Workspace?.Page == WorkspacePage.Accounts, "Opening Add account reset the workspace");
            await Shot(window, $"integration-account-add-{mode}-short");
            await Dispatcher.UIThread.InvokeAsync(() => ((LoginViewModel)window.DataContext!).CancelCommand.Execute(null));
            await Until(() => ReferenceEquals(window.DataContext, original), "Cancel from Add account did not return to the same shell");
            Expect(original.Workspace?.Page == WorkspacePage.Accounts,
                $"Cancel from Add account lost the accounts page (page: {original.Workspace?.Page})");
            Expect(original.Draft == "Черновик первого аккаунта",
                $"Cancel from Add account lost the chat draft (length: {original.Draft.Length})");
            await Dispatcher.UIThread.InvokeAsync(original.BackWorkspace);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Resize(window, 1180);
            window.Height = 780;
            ThemeSettings.Apply(ThemeSettings.Presets[0]);
        });
        await OnUiAsync(() => original.SwitchAccountCommand.ExecuteAsync(
            original.SavedAccounts.Single(account => account.UserId == spareProfile.Id)));
        reauth = window.DataContext as LoginViewModel ?? throw new Exception("Saved expired account did not ask for password");
        reauth.Password = data.GetProperty("fixture_password").GetString()!;
        await OnUiAsync(() => reauth.SubmitCommand.ExecuteAsync(null));
        var second = window.DataContext as ShellViewModel ?? throw new Exception("Recovery did not open the second account");
        await Until(() => second.Status == "онлайн", "Recovered account did not connect");
        Expect(original.IsClosed && second.CurrentIdentity == savedSpare.Identity && second.Chats.Count == 0 &&
            second.Messages.Count == 0 && second.Draft.Length == 0 && second.PinList.Count == 0 &&
            second.ImageComposer == null, "State leaked to the second account");
        await Shot(window, "integration-second-account");

        await OnUiAsync(() => second.SwitchAccountCommand.ExecuteAsync(savedOriginal));
        var restored = window.DataContext as ShellViewModel ?? throw new Exception("Switch back did not open Desktop");
        Expect(second.IsClosed && restored.CurrentIdentity == savedOriginal.Identity, "Wrong account after switch back");
        await Until(() => restored.Chats.Any(c => c.Id == chatId), "Original conversation did not return");
        restored.SelectedChat = restored.Chats.Single(c => c.Id == chatId);
        await Until(() => restored.PinList.Any(pin => pin.Local && pin.MessageId == oldPin) &&
            restored.Messages.Any(message => message.Text == IntegrationPhotoCaption && message.Images.Count == 1),
            "The original account lost its pin or photo");
        var log = window.GetVisualDescendants().OfType<ShellView>().Single().FindControl<ListBox>("Log")!;
        await Until(() =>
        {
            var scroll = log.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            return !restored.IsOpeningChat && scroll is { Viewport.Height: > 0 } &&
                scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 3;
        }, "Reopening the conversation after an account switch did not show the latest messages");
        await Shot(window, "integration-account-return");
        Console.WriteLine("PASS account UI: expired session, cancel with draft, reauthentication, isolation and return");

        static StoredAccount Snapshot(MessengerClient client, ProfileDto profile) =>
            new(client.ServerBase, profile.Id, profile.Tag, profile.DisplayName, client.Token!,
                ServerFingerprint: client.ServerFingerprint);
    }
}
