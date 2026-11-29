using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

public sealed record PinListItem(string MessageId, string Text, bool Local, bool CanRemove,
    bool Mine, string? Sender, string? Time, long? Sequence = null, DateTimeOffset? SentAt = null)
{
    public string Scope => "Для всех";
    public string OpenLabel => "Перейти к сообщению: " + MessageMapper.Trim(Text, 120);
    public string RemoveLabel => "Открепить для всех";
    public string Attribution => string.Join(" · ", new[] { Mine ? "Вы" : Sender, Time }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

public partial class ShellViewModel
{
    private readonly List<PinListItem> _stripPins = new();
    public ObservableCollection<PinListItem> PinList { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WorkspaceTitle))]
    private bool _showingPinnedMessages;

    public bool PinListEmpty => PinList.Count == 0;

    void RefreshPinList()
    {
        var previous = ShownPin?.MessageId;
        PinList.Clear();
        if (SelectedChat is { } chat)
        {
            foreach (var pin in _pins.Select(p => MakePin(p.MessageId, p.Text, false, CanManagePins, p.SenderId, p.SentAt, p.Sequence))
                         .OrderByDescending(p => p.Sequence)
                         .ThenByDescending(p => p.SentAt))
                PinList.Add(pin);
        }
        _stripPins.Clear();
        _stripPins.AddRange(PinList.DistinctBy(pin => pin.MessageId));
        var index = _stripPins.FindIndex(pin => pin.MessageId == previous);
        _pinIndex = SelectedChat == null || index < 0 ? 0 : index;
        NotifyPinStrip();
        OnPropertyChanged(nameof(PinListEmpty));
    }

    PinListItem MakePin(string id, string text, bool local, bool canRemove, string? senderId, DateTimeOffset? sentAt, long? sequence)
    {
        var mine = senderId == _me.Id;
        var name = senderId is { } sender && !mine && IsGroup && _names.TryGetValue(sender, out var knownName)
            ? knownName : null;
        return new(id, text, local, canRemove, mine, name, sentAt?.ToLocalTime().ToString("dd.MM.yyyy · HH:mm"), sequence, sentAt);
    }

    [RelayCommand]
    void ShowPinList()
    {
        if (!HasChat) return;
        RefreshPinList();
        ShowingPinnedMessages = true;
    }

    [RelayCommand]
    void ClosePinList() => ShowingPinnedMessages = false;

    [RelayCommand]
    async Task OpenPinFromList(PinListItem pin)
    {
        if (SelectedChat is not { } chat) return;
        ResetWorkspace();
        ClosePinList();
        await JumpToMessage(chat, pin.MessageId, cyclePin: true);
    }

    [RelayCommand]
    async Task RemovePinFromList(PinListItem pin)
    {
        if (SelectedChat is not { } chat) return;
        try
        {
            if (!CanManagePins) return;
            await _api.UnpinMessage(chat.Id, pin.MessageId);
            if (SelectedChat?.Id == chat.Id) RemovePin(pin.MessageId);
            RefreshPinList();
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }
}
