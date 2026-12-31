using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private NativeRequest? _request;
    private IReadOnlyList<NativeMessage> _rendered = [];
    private bool _prepend;
    private int _match = -1;

    private void FindMessages(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = true;
        FindText.Focus();
        FindText.SelectAll();
        FindMatch(0);
    }

    private void EndFind(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = false;
        FindMatch(0);
        Prompt.Focus();
    }

    private void FindChanged(object? sender, TextChangedEventArgs e) => FindMatch(0);
    private void NextMatch(object? sender, RoutedEventArgs e) => FindMatch(1);
    private void PreviousMatch(object? sender, RoutedEventArgs e) => FindMatch(-1);

    private void FindMatch(int direction, bool scroll = true)
    {
        if (_match >= 0 && _match < Messages.Children.Count) Messages.Children[_match].Classes.Remove("match");
        var query = FindBar.IsVisible ? FindText.Text?.Trim() : null;
        var hits = new List<int>();
        if (!string.IsNullOrEmpty(query))
            for (var i = 0; i < _rendered.Count; i++)
                if (_rendered[i].Text.Contains(query, StringComparison.OrdinalIgnoreCase)) hits.Add(i);

        Previous.IsEnabled = Next.IsEnabled = hits.Count > 1;
        if (hits.Count == 0)
        {
            _match = -1;
            Matches.Text = string.IsNullOrEmpty(query) ? "" : "No messages";
            return;
        }
        var index = hits.IndexOf(_match);
        index = index < 0 || (direction == 0 && scroll) ? 0 : (index + direction + hits.Count) % hits.Count;
        _match = hits[index];
        Matches.Text = $"{index + 1} of {hits.Count}";
        var card = Messages.Children[_match];
        card.Classes.Add("match");
        if (scroll) card.BringIntoView();
    }

    private void Watch(SessionTab tab)
    {
        tab.Cancel();
        var watch = tab.Watch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = RunAsync(async () =>
        {
            using (watch)
            {
                try
                {
                    await foreach (var update in _sessions.WatchAsync(tab.Session!.Id, watch.Token, tab.HistoryLimit))
                    {
                        if (tab.Watch != watch) break;
                        var previous = tab.Conversation;
                        if (!ReferenceEquals(previous?.Request, update.Request)) tab.AnswerDraft = null;
                        tab.Conversation = update;
                        if (previous?.Busy != update.Busy || !ReferenceEquals(previous?.Request, update.Request))
                            tab.UpdateCaption();
                        if (_current == tab) RenderConversation(tab);
                        if (previous?.Busy == true && !update.Busy) _ = RunAsync(ReloadAsync);
                    }
                }
                finally
                {
                    if (tab.Watch == watch) tab.Watch = null;
                }
            }
        });
    }

    private void LoadEarlier(object? sender, RoutedEventArgs e)
    {
        if (_current is not { Session: not null } tab || tab.Conversation?.Request is not null) return;
        _prepend = true;
        Earlier.IsVisible = false;
        tab.HistoryLimit += 100;
        Watch(tab);
    }

    private void ResetTranscript()
    {
        FindBar.IsVisible = false;
        FindText.Text = "";
        _match = -1;
        _rendered = [];
        _prepend = false;
        Messages.Children.Clear();
        ShowRequest(null);
    }

    private void RenderConversation(SessionTab tab)
    {
        var conversation = tab.Conversation;
        var messages = conversation?.Messages ?? [];
        ShowRequest(conversation?.Request);
        UpdateComposer(tab);
        Welcome.IsVisible = tab.Session is null;
        History.IsVisible = !Welcome.IsVisible;
        Earlier.IsVisible = conversation is { HasEarlier: true, Request: null };
        var firstChanged = 0;
        while (firstChanged < Math.Min(_rendered.Count, messages.Count) && _rendered[firstChanged] == messages[firstChanged])
            firstChanged++;
        if (firstChanged == messages.Count && firstChanged == _rendered.Count) return;

        // Follow the tail while streaming unless the reader has scrolled into the history.
        var oldHeight = History.Extent.Height;
        var offset = History.Offset;
        var follow = _rendered.Count == 0 || oldHeight - History.Viewport.Height - offset.Y < 36;
        var prepend = _prepend;
        _prepend = false;
        for (var index = Messages.Children.Count - 1; index >= firstChanged; index--) Messages.Children.RemoveAt(index);
        for (var index = firstChanged; index < messages.Count; index++) Messages.Children.Add(MessageCard(messages[index]));
        _rendered = messages;
        if (FindBar.IsVisible) FindMatch(0, scroll: false);
        if ((follow && _match < 0) || prepend) Dispatcher.UIThread.Post(() =>
        {
            if (_current != tab) return;
            if (prepend) History.Offset = new Vector(0, Math.Max(0, offset.Y + History.Extent.Height - oldHeight));
            else History.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private Control MessageCard(NativeMessage message)
    {
        var color = Brush.Parse(message.Role switch
        {
            "Assistant" => "#90ADFF",
            "Tool" => "#78D9B6",
            "You" => "#C9B0FF",
            _ => "#E8BE72",
        });
        var header = new DockPanel();
        var copy = new Button { Content = "Copy", Classes = { "flat" }, FontSize = 12, Padding = new Thickness(6, 2) };
        copy.Click += (_, _) => _ = RunAsync(async () =>
        {
            if (_window.Clipboard is { } clipboard) await clipboard.SetTextAsync(message.Text);
        });
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        header.Children.Add(new TextBlock
        {
            Text = message.Role, FontWeight = FontWeight.SemiBold, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
        });
        var body = new StackPanel { Spacing = 6, Children = { header } };
        if (message.Role == "Assistant") body.Children.Add(NativeMarkdown.Render(message.Text));
        else
        {
            var text = new SelectableTextBlock { Text = message.Text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
            if (message.Role == "Tool") text.FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace");
            if (message.Role == "Tool" && message.Text.Length > 420)
                body.Children.Add(new Expander { Header = "Show output", Content = text, HorizontalAlignment = HorizontalAlignment.Stretch });
            else body.Children.Add(text);
        }
        return new Border
        {
            Child = body, Classes = { "message", message.Role },
            BorderThickness = new Thickness(2, 0, 0, 0), BorderBrush = color, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(14, 8, 12, 12),
        };
    }

    private void ShowRequest(NativeRequest? request)
    {
        if (ReferenceEquals(_request, request)) return;
        _request = request;
        Review.IsVisible = request is not null;
        Choices.Children.Clear();
        Answer.Text = request?.AllowText == true ? _current?.AnswerDraft : null;
        if (request is null) return;
        Review.IsEnabled = true;
        RequestTitle.Text = request.Title;
        RequestDetail.Text = request.Detail;
        Answer.IsVisible = request.AllowText;
        foreach (var choice in request.Choices) AddOption(choice, () => choice);
        if (request.AllowText) AddOption("Submit", () => Answer.Text ?? "");
        AddOption("Cancel", () => null);

        void AddOption(string label, Func<string?> response)
        {
            var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 }, Margin = new Thickness(0, 0, 7, 4) };
            button.Click += (_, _) => _ = RunAsync(async () =>
            {
                if (!ReferenceEquals(request, _request)) return;
                Review.IsEnabled = false;
                try { await request.RespondAsync(response(), _lifetime.Token); }
                catch
                {
                    if (ReferenceEquals(request, _request)) Review.IsEnabled = true;
                    throw;
                }
            });
            Choices.Children.Add(button);
        }
    }
}
