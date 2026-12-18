using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    internal const string MessageSearchOverlay = "message-search";
    CancellationTokenSource? _messageSearchCancellation;
    CancellationTokenSource? _searchContextCancellation;
    int _messageSearchGeneration;
    string? _searchContextMessageId;
    public ObservableCollection<MessageSearchHit> MessageSearchResults { get; } = new();
    [ObservableProperty] string _messageSearchQuery = "";
    [ObservableProperty] bool _messageSearchBusy;
    [ObservableProperty] string _messageSearchStatus = "Введите слова или опишите, что хотите найти.";
    [ObservableProperty] bool _isViewingSearchContext;

    [RelayCommand]
    void OpenMessageSearch()
    {
        if (_closed || !HasChat || IsOpeningChat || OverlayOpen) return;
        Overlay = MessageSearchOverlay;
        QueueMessageSearch();
    }

    partial void OnMessageSearchQueryChanged(string value) => QueueMessageSearch();

    void CancelMessageSearch()
    {
        ++_messageSearchGeneration;
        _searchContextCancellation?.Cancel();
        _messageSearchCancellation?.Cancel();
        _messageSearchCancellation = null;
        MessageSearchBusy = false;
    }

    void QueueMessageSearch()
    {
        CancelMessageSearch();
        MessageSearchResults.Clear();
        if (_closed || Overlay != MessageSearchOverlay || SelectedChat is not { } chat) return;
        var query = MessageSearchQuery.Trim();
        if (query.Length is < 2 or > 512)
        {
            MessageSearchStatus = query.Length > 512 ? "Запрос должен быть не длиннее 512 символов."
                : "Введите хотя бы два символа или опишите, что хотите найти.";
            return;
        }
        var cancellation = new CancellationTokenSource();
        _messageSearchCancellation = cancellation;
        MessageSearchBusy = true;
        MessageSearchStatus = "Ищем сообщения…";
        _ = SearchMessages(chat.Id, query, cancellation);
    }

    [RelayCommand] void RetryMessageSearch() => QueueMessageSearch();

    void RefreshMessageSearch(WsEventDto evt)
    {
        if (Overlay == MessageSearchOverlay && evt.ChatId == SelectedChat?.Id &&
            evt.Type is "message" or "message_edited" or "message_deleted") QueueMessageSearch();
    }

    async Task SearchMessages(string chatId, string query, CancellationTokenSource cancellation)
    {
        bool Current() => !_closed && ReferenceEquals(_messageSearchCancellation, cancellation) &&
            SelectedChat?.Id == chatId && Overlay == MessageSearchOverlay;
        try
        {
            await Task.Delay(300, cancellation.Token);
            var result = await _api.SearchMessages(chatId, query, cancellation.Token);
            if (!Current()) return;
            foreach (var hit in result.Items) MessageSearchResults.Add(hit);
            MessageSearchStatus = result.Indexing ? "История ещё индексируется. Результаты пока неполные — повторите поиск позже."
                : result.Items.Count == 0 ? "Подходящие сообщения не найдены." : $"Найдено: {result.Items.Count}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            MessageSearchStatus = ex switch
            {
                ApiException { Status: 404 } => "Чат больше недоступен.",
                ApiException { Code: "search_disabled" } => "Поиск по смыслу отключён на этом сервере.",
                ApiException { Status: 405 } => "Сервер пока не поддерживает поиск по сообщениям.",
                ApiException { Status: 429 } => "Поиск занят. Попробуйте ещё раз.",
                _ => "Поиск сейчас недоступен. Проверьте соединение и попробуйте ещё раз."
            };
        }
        finally
        {
            if (Current()) { MessageSearchBusy = false; _messageSearchCancellation = null; }
            cancellation.Dispose();
        }
    }

    [RelayCommand]
    async Task OpenMessageSearchResult(MessageSearchHit? result)
    {
        if (result == null || SelectedChat is not { } chat || Overlay != MessageSearchOverlay) return;
        if (Messages.Any(m => m.Id == result.MessageId))
        {
            CloseOverlay();
            RevealMessage(result.MessageId, false);
            return;
        }
        if (await LoadSearchContext(chat, result.MessageId, _messageSearchGeneration)) CloseOverlay();
    }

    async Task<bool> LoadSearchContext(ChatItem chat, string messageId, int? searchGeneration = null)
    {
        CancelHistoryLoad();
        var generation = _openGen;
        var historyVersion = HistoryVersion(chat.Id);
        var fetch = ++_historyFetch;
        using var cancellation = new CancellationTokenSource();
        if (searchGeneration.HasValue) _searchContextCancellation = cancellation;
        _historyCancellation = cancellation;
        IsLoadingHistory = true;
        try
        {
            var result = await _api.GetMessageContext(chat.Id, messageId, cancellation.Token);
            if (!SameChat(generation, chat.Id) || fetch != _historyFetch ||
                searchGeneration.HasValue && searchGeneration != _messageSearchGeneration) return false;
            if (result.Messages.All(m => m.Id != messageId)) throw new InvalidDataException("Сообщение недоступно.");
            ClearGroupActivity();
            Messages.Clear();
            InsertOlder(result.Messages);
            HasMore = result.HasOlder;
            _searchContextMessageId = messageId;
            IsViewingSearchContext = true;
            if (historyVersion == HistoryVersion(chat.Id))
                CacheHistory(store => { foreach (var message in result.Messages) store.PutMessage(chat.Id, message); });
            UpdateTimeline();
            RevealMessage(messageId, false);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
        catch (Exception)
        {
            if (SameChat(generation, chat.Id) && (!searchGeneration.HasValue || searchGeneration == _messageSearchGeneration))
            {
                Error = "Не удалось открыть сообщение. Оно могло быть удалено или соединение потеряно.";
                MessageSearchStatus = Error;
            }
            return false;
        }
        finally
        {
            if (ReferenceEquals(_searchContextCancellation, cancellation)) _searchContextCancellation = null;
            if (fetch == _historyFetch) { _historyCancellation = null; IsLoadingHistory = false; }
        }
    }

    [RelayCommand]
    async Task ReturnToLatestMessages()
    {
        try
        {
            await ReloadMessages();
            if (!IsViewingSearchContext && SelectedChat is { } chat) chat.Unread = false;
            _ = LoadGroupActivity(SelectedChat);
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }
}
