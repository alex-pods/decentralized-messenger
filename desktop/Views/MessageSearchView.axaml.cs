using Avalonia.Controls;

namespace MessengerDesktop.Views;

public partial class MessageSearchView : UserControl
{
    public MessageSearchView() => InitializeComponent();
    internal void FocusQuery() => Query.Focus();
}
