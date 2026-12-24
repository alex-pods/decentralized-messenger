using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MessengerDesktop.Views;
using MessengerDesktop.Views.Dialogs;

namespace MessengerDesktop;

public static partial class Preview
{
    private sealed class HeldDirectoryResponse(string tag)
    {
        internal string Tag { get; } = tag;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    static async Task AuditDelayedDirectory(Window window, ShellViewModel vm, SequenceHistoryTransport transport)
    {
        var oldTag = "searchslow";
        var newTag = "searchfast";
        await Register(oldTag);
        await Register(newTag);
        var shell = window.GetVisualDescendants().OfType<ShellView>().Single();
        var sidebar = shell.FindControl<TextBox>("ChatSearch")!;
        var people = shell.FindControl<ItemsControl>("PeopleMatches")!;
        var previousChat = vm.SelectedChat?.Id;

        var held = new HeldDirectoryResponse(oldTag);
        transport.DirectoryResponse = held;
        sidebar.Focus();
        sidebar.Text = "@" + oldTag;
        await held.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        PressKey(sidebar, Key.Enter);
        held.Release.SetResult();
        await Until(() => people.Items.OfType<UserCardDto>().Any(user => user.Tag == oldTag),
            "Delayed directory result did not render");
        Expect(sidebar.Text == "@" + oldTag && vm.SelectedChat?.Id == previousChat,
            "Enter pressed during lookup opened the delayed result");
        sidebar.Clear();

        held = new HeldDirectoryResponse(oldTag);
        transport.DirectoryResponse = held;
        vm.ShowDirectCommand.Execute(null);
        await Until(() => shell.GetVisualDescendants().OfType<PeopleSearch>().Any(item => item.IsEffectivelyVisible),
            "The new chat picker did not become visible for the delayed search");
        var picker = shell.GetVisualDescendants().OfType<PeopleSearch>().Single(item => item.IsEffectivelyVisible);
        var tag = picker.FindControl<TextBox>("PersonTag")!;
        tag.Focus();
        tag.Text = "@" + oldTag;
        await held.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        PressKey(tag, Key.Enter);
        tag.Text = "@" + newTag;
        await Until(() => !vm.Searching && vm.SearchResults.OfType<UserCardDto>().SingleOrDefault()?.Tag == newTag,
            "The newer search did not finish before the delayed request");
        held.Release.SetResult();
        await held.Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Expect(vm.IsOpeningDirectChat && vm.SelectedChat?.Id == previousChat &&
            vm.SearchResults.Count == 1 && vm.SearchResults[0].Tag == newTag,
            "An old directory response replaced the new selection or opened a chat");
        vm.CloseOverlayCommand.Execute(null);
        transport.DirectoryResponse = null;
        Console.WriteLine("PASS directory keyboard: pending Enter is ignored and out-of-order results preserve the current query");

        async Task Register(string login)
        {
            using var user = new MessengerClient(Server!);
            await user.Register(login, "search-fixture-password");
        }
    }
}
