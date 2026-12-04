using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MessengerDesktop.Appearance;
using MessengerDesktop.Views;
using MessengerDesktop.Views.Dialogs;

namespace MessengerDesktop;

public static partial class Preview
{
    static async Task AuditFinalScreens(Window window, Navigator nav, ShellViewModel active)
    {
        await AuditShortPopups(window, active);
        var transport = new ScreenAuditTransport();
        using var api = new MessengerClient(Server!, handler: transport);
        var tag = "audit" + Guid.NewGuid().ToString("N")[..9];
        var password = Guid.NewGuid().ToString("N");
        await api.Register(tag, password);
        await api.Login(tag, password);
        var me = await api.GetMe();
        var vm = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            active.ReleaseResources();
            var shell = new ShellViewModel(nav, api, me);
            nav.Go(shell);
            return shell;
        });
        var view = await Dispatcher.UIThread.InvokeAsync(() => window.GetVisualDescendants().OfType<ShellView>().Single());
        var chatStatus = view.FindControl<TextBlock>("ChatEmpty")!;
        await Until(() => chatStatus.IsEffectivelyVisible && chatStatus.Text == "Загрузка чатов…", "The chat list shows an empty account while loading");
        await Shot(window, "review-states/loading-chats");
        transport.ReleaseList.TrySetResult();
        await Until(() => vm.ChatListError != null && !vm.ChatListLoading, "Initial chat list failure did not finish");
        var retryList = view.FindControl<Button>("RetryChatList")!;
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Until(() => retryList.IsEffectivelyVisible && retryList.IsEnabled, "Chat list error has no usable retry");
            await Shot(window, $"review-states/chats-error-{(theme.Dark ? "dark" : "light")}");
        }
        transport.FailList = false;
        await Dispatcher.UIThread.InvokeAsync(() => { retryList.Focus(); PressKey(retryList, Key.Enter); });
        await Until(() => chatStatus.Text == "Чатов пока нет" && !retryList.IsEffectivelyVisible, "Chat list retry did not reveal the empty account");
        var search = view.FindControl<TextBox>("ChatSearch")!;
        var status = view.FindControl<TextBlock>("SearchStatus")!;
        var retrySearch = view.FindControl<Button>("RetrySearch")!;
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var mode = theme.Dark ? "dark" : "light";
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Shot(window, $"review-states/chats-empty-{mode}");
            transport.FailDirectory = true;
            await Dispatcher.UIThread.InvokeAsync(() => search.Text = "@absent" + mode);
            await Until(() => retrySearch.IsEffectivelyVisible, "Directory lookup error has no retry");
            await Shot(window, $"review-states/search-error-{mode}");
            transport.FailDirectory = false;
            await Dispatcher.UIThread.InvokeAsync(() => PressKey(search, Key.Enter));
            await Until(() => status.Text == "Ничего не найдено" && !retrySearch.IsEffectivelyVisible, "Search retry did not replace the error with the result");
            await Shot(window, $"review-states/search-empty-{mode}");
            await Dispatcher.UIThread.InvokeAsync(search.Clear);
        }

        var chat = await api.CreateDirect(active.CurrentUserId);
        await OnUiAsync(() => vm.ReloadChatsCommand.ExecuteAsync(null));
        transport.FailHistory = true;
        transport.FailPins = true;
        await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedChat = vm.Chats.Single(c => c.Id == chat));
        var problem = view.FindControl<StackPanel>("ConversationProblem")!;
        var noMessages = view.FindControl<TextBlock>("NoMessages")!;
        var composer = view.FindControl<Border>("ConversationComposer")!;
        await Until(() => problem.IsEffectivelyVisible && !noMessages.IsEffectivelyVisible && !vm.IsOpeningChat,
            "History failure looks like an empty chat");
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Shot(window, $"review-states/chat-error-{(theme.Dark ? "dark" : "light")}");
        }
        transport.FailHistory = false;
        await Dispatcher.UIThread.InvokeAsync(() => PressKey(problem.Children.OfType<Button>().Single(), Key.Enter));
        await Until(() => noMessages.IsEffectivelyVisible && !problem.IsEffectivelyVisible && !vm.PinsLoading && vm.PinsLoadError != null,
            "History retry or the pins error state failed");
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var mode = theme.Dark ? "dark" : "light";
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Shot(window, $"review-states/chat-empty-{mode}");
            await Dispatcher.UIThread.InvokeAsync(() => vm.NavigateWorkspace(WorkspacePage.Pins));
            await Until(() => window.GetVisualDescendants().OfType<PinnedMessagesView>().Any(pins => pins.IsEffectivelyVisible),
                "Pinned messages error is not reachable");
            await Shot(window, $"review-states/pins-error-{mode}");
            await Dispatcher.UIThread.InvokeAsync(vm.BackWorkspace);
        }
        transport.FailPins = false;
        await OnUiAsync(() => vm.RetryPinsCommand.ExecuteAsync(null));
        Expect(vm.PinListEmpty && vm.PinsLoadError == null, "Retry did not distinguish an empty list of pins from a load error");

        var input = view.FindControl<TextBox>("ComposerInput")!;
        var notice = view.FindControl<Border>("ShellErrorBanner")!;
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var mode = theme.Dark ? "dark" : "light";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ThemeSettings.Apply(theme);
                vm.Draft = "Черновик остаётся в поле";
                input.Focus();
                vm.Error = string.Concat(Enumerable.Repeat("Не удалось отправить сообщение. Проверьте соединение и попробуйте ещё раз. ", 7));
            });
            await Until(() => notice.IsEffectivelyVisible && input.IsFocused &&
                composer.TranslatePoint(new Point(0, composer.Bounds.Height), view)!.Value.Y <=
                notice.TranslatePoint(default, view)!.Value.Y + .5, "An error covers the composer or steals its focus");
            await Shot(window, $"review-states/composer-error-{mode}");
            var dismiss = notice.GetVisualDescendants().OfType<DismissButton>().Single();
            await Dispatcher.UIThread.InvokeAsync(() => { dismiss.Focus(); PressKey(dismiss, Key.Enter); });
            await Until(() => !notice.IsEffectivelyVisible && vm.Draft == "Черновик остаётся в поле", "Dismissing the error lost the draft");
        }
        await AuditWorkspaceFailures(window, vm, api, active.CurrentUserId, transport);
        Console.WriteLine("PASS empty and error states: initial chat list, search, history, pins, retry and composer in both themes");
        await Dispatcher.UIThread.InvokeAsync(vm.ReleaseResources);
    }

    static async Task AuditShortPopups(Window window, ShellViewModel vm)
    {
        Directory.CreateDirectory(Path.Combine(OutDir, "review-states"));
        var view = window.GetVisualDescendants().OfType<ShellView>().Single();
        var log = view.FindControl<ListBox>("Log")!;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.CloseOverlayCommand.Execute(null);
            vm.ResetWorkspace();
            vm.SelectedChat = vm.Chats.First(c => c.Title.StartsWith("Максим"));
            Resize(window, 360);
            window.Height = window.MinHeight;
        });
        await Until(() => log.IsEffectivelyVisible && vm.Messages.Any(message => message.Mine), "Popup test has no loaded messages");
        var message = vm.Messages.Last(item => item.Mine);
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            var mode = theme.Dark ? "dark" : "light";
            var menu = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ThemeSettings.Apply(theme);
                view.OpenMessageMenu(log, message);
                return view.ActiveMessageMenu!;
            });
            await Until(() => menu.IsOpen && menu.Bounds.Width > 0, "Message menu did not open");
            var picker = (ReactionPicker)menu.Items.OfType<MenuItem>().First().Header!;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var entry = menu.Items.OfType<MenuItem>().First();
                PressKey(entry, Key.Right);
                Expect(picker.Choices[0].IsFocused, "Reactions cannot be reached from the keyboard");
                var more = picker.MoreButton!;
                more.Focus();
                PressKey(more, Key.Enter);
            });
            await Until(() => picker.Choices.All(button => button.IsEffectivelyVisible),
                "Expanded reactions are unavailable");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Expect(menu.Bounds.Width <= window.ClientSize.Width - 16 && menu.Bounds.Height <= window.ClientSize.Height,
                    "Expanded message menu does not fit the short window");
                AssertInside(picker, menu);
                foreach (var button in picker.Choices) AssertInside(button, picker);
            });
            await Shot(menu, $"review-states/message-menu-{mode}");
            await Dispatcher.UIThread.InvokeAsync(() => PressKey(picker.Choices.Single(button => button.IsFocused), Key.Escape));
            await Until(() => !menu.IsOpen && view.ActiveMessageMenu == null, "Escape did not dismiss the message menu");

            var anchor = view.FindControl<TextBox>("ComposerInput")!;
            Task<bool>? outcome = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                anchor.Focus();
                outcome = ConfirmAction.Show(anchor, "Удалить сообщение у всех?",
                    "Сообщение исчезнет у всех участников.", "Удалить у всех");
            });
            await Until(() => window.OwnedWindows.OfType<Window>().Any(dialog => dialog.IsVisible), "Confirmation did not open");
            var confirmation = window.OwnedWindows.OfType<Window>().Single(dialog => dialog.IsVisible);
            var cancel = confirmation.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Отмена"));
            await Until(() => cancel.IsFocused, "Destructive confirmation did not focus Cancel");
            await Shot(confirmation, $"review-states/confirm-delete-{mode}");
            await Dispatcher.UIThread.InvokeAsync(() => PressKey(cancel, Key.Escape));
            Expect(!await outcome! && !message.IsDeleted, "Escape confirmed a destructive action");
            await Until(() => anchor.IsFocused, "Closing confirmation did not restore focus");

            var forward = view.FindControl<ForwardPicker>("ForwardPanel")!;
            var destination = forward.FindControl<TextBox>("DestinationSearch")!;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SelectedMessage = message;
                vm.ShowForwardCommand.Execute(null);
                destination.Text = "несуществующий получатель";
            });
            await Until(() => forward.FindControl<TextBlock>("NoResults")!.IsEffectivelyVisible &&
                !forward.FindControl<Button>("SendForward")!.IsEnabled, "An empty forwarding result can still send");
            await Shot(window, $"review-states/forward-empty-{mode}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                PressKey(destination, Key.Escape);
                PressKey(destination, Key.Escape);
            });
            await Until(() => !vm.OverlayOpen, "Escape did not leave the forwarding dialog");
        }
        Console.WriteLine("PASS short popups: reactions from keyboard, expanded menu bounds, Escape, safe confirmation and focus return in both themes");
    }

    static async Task AuditWorkspaceFailures(Window window, ShellViewModel vm, MessengerClient api, string userId, ScreenAuditTransport transport)
    {
        transport.ProfileFailure = HttpStatusCode.ServiceUnavailable;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.SelectedChat = null;
            vm.NavigateWorkspace(WorkspacePage.Contact, userId);
        });
        var profile = window.GetVisualDescendants().OfType<UserProfilePage>().Single();
        var profileError = profile.FindControl<TextBlock>("ErrorText")!;
        var profileRetry = profile.FindControl<Button>("Retry")!;
        await Until(() => profileRetry.IsEffectivelyVisible && !profile.FindControl<Button>("WriteMessage")!.IsEffectivelyVisible,
            "Unavailable profile exposes the write action");
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Shot(window, $"review-states/profile-error-{(theme.Dark ? "dark" : "light")}");
        }
        transport.ProfileFailure = HttpStatusCode.NotFound;
        await Dispatcher.UIThread.InvokeAsync(() => PressKey(profileRetry, Key.Enter));
        await Until(() => profileError.Text == "Профиль недоступен." && !profileRetry.IsEffectivelyVisible,
            "An inaccessible profile is reported as a network error");
        transport.ProfileFailure = HttpStatusCode.OK;
        await Dispatcher.UIThread.InvokeAsync(vm.BackWorkspace);

        var first = await api.CreateGroup("Команда аудита", [userId]);
        var second = await api.CreateGroup("Вторая группа", []);
        await OnUiAsync(() => vm.ReloadChatsCommand.ExecuteAsync(null));
        await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedChat = vm.Chats.Single(c => c.Id == first));
        await OnUiAsync(() => vm.ShowMembersCommand.ExecuteAsync(null));
        Expect(vm.Members.Any(member => member.Id == userId), "Member fixture did not load");
        transport.FailMembers = true;
        await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedChat = vm.Chats.Single(c => c.Id == second));
        await OnUiAsync(() => vm.ShowMembersCommand.ExecuteAsync(null));
        await Until(() => vm.MembersLoadError != null && !vm.MembersLoading && vm.Members.Count == 0,
            "Failed group load displayed members from the previous group");
        var details = window.GetVisualDescendants().OfType<ConversationDetails>().Single(control => control.IsEffectivelyVisible);
        Expect(!details.FindControl<TextBox>("MemberFilter")!.IsEffectivelyVisible, "A failed group search looked like an empty member list");
        foreach (var theme in ThemeSettings.Presets.Take(2))
        {
            await Dispatcher.UIThread.InvokeAsync(() => ThemeSettings.Apply(theme));
            await Shot(window, $"review-states/members-error-{(theme.Dark ? "dark" : "light")}");
        }
        transport.FailMembers = false;
        await OnUiAsync(() => vm.RetryMembersCommand.ExecuteAsync(null));
        Expect(vm.Members.Count == 1 && vm.Members[0].Id == vm.CurrentUserId && vm.MembersLoadError == null,
            "Retry did not load the right group");
        Console.WriteLine("PASS workspace errors: profile unavailable versus connection failure, group retry and stale row isolation");
    }

    static void AssertInside(Control child, Control parent)
    {
        var offset = child.TranslatePoint(default, parent)!.Value;
        Expect(offset.X >= -.5 && offset.Y >= -.5 && offset.X + child.Bounds.Width <= parent.Bounds.Width + .5 &&
               offset.Y + child.Bounds.Height <= parent.Bounds.Height + .5, $"{child.GetType().Name} was clipped");
    }

    sealed class ScreenAuditTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        public readonly TaskCompletionSource ReleaseList = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool FailList = true;
        public volatile bool FailDirectory;
        public volatile bool FailHistory;
        public volatile bool FailPins;
        public volatile bool FailMembers;
        public volatile HttpStatusCode ProfileFailure = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/chats", StringComparison.Ordinal))
                {
                    await ReleaseList.Task.WaitAsync(ct);
                    if (FailList) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                if (FailDirectory && path.EndsWith("/users/search", StringComparison.Ordinal) ||
                    FailHistory && path.EndsWith("/messages", StringComparison.Ordinal) ||
                    FailPins && path.EndsWith("/pins", StringComparison.Ordinal) ||
                    FailMembers && path.EndsWith("/members", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (ProfileFailure != HttpStatusCode.OK && path.Contains("/users/", StringComparison.Ordinal) &&
                    !path.EndsWith("/me", StringComparison.Ordinal) && !path.EndsWith("/avatar", StringComparison.Ordinal))
                    return new HttpResponseMessage(ProfileFailure);
            }
            return await base.SendAsync(request, ct);
        }
    }
}
