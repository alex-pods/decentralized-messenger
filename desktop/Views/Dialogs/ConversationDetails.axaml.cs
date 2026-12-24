using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MessengerDesktop.Views.Dialogs;

public partial class ConversationDetails : UserControl
{
    public ConversationDetails() => InitializeComponent();

    void OnFilterChanged(object? sender, TextChangedEventArgs e) =>
        MemberDirectory?.Filter(MemberFilter.Text);

    void OnInviteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel vm) vm.ShowInvite();
    }

    void OnPinsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel vm) return;
        vm.ShowPinListCommand.Execute(null);
    }
    async void OnHideClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || vm.SelectedChat is not { } chat) return;
        if (await ConfirmAction.Show(this, "Скрыть чат?", "Чат исчезнет только из вашего списка. У собеседников переписка останется.", "Скрыть") && vm.SelectedChat?.Id == chat.Id)
            await vm.HideChatCommand.ExecuteAsync(null);
    }
    async void OnLeaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || vm.SelectedChat is not { } chat) return;
        if (await ConfirmAction.Show(this, "Покинуть группу?", $"Вы покинете «{chat.Title}». Для возвращения потребуется приглашение.", "Выйти") && vm.SelectedChat?.Id == chat.Id)
            await vm.LeaveChatCommand.ExecuteAsync(null);
    }
}
