namespace MessengerDesktop;

public partial class ShellViewModel
{
    public async Task<string?> OpenUserConversation(string userId)
    {
        if (userId == _me.Id) return "Это ваш профиль";
        var origin = Workspace;
        var chatId = SelectedChat?.Id;
        try
        {
            var chat = await FindOrCreateDirect(userId);
            if (!_closed && ReferenceEquals(origin, Workspace) && chatId == SelectedChat?.Id)
                OpenConversation(chat);
            return null;
        }
        catch (Exception ex) { return Friendly(ex); }
    }

    void OpenConversation(ChatItem chat)
    {
        CloseOverlay();
        ResetWorkspace();
        SelectedChat = chat;
        ConversationOpened?.Invoke();
    }
}
