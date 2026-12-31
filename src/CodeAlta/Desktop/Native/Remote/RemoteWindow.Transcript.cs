using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Native;

internal sealed partial class RemoteWindow
{
    private IReadOnlyList<NativeMessage> _rendered = [];

    private void Open(string? id)
    {
        _watch?.Cancel();
        _watch = null;
        _conversation = _machine is not null && id is not null ? new RemoteConversation(_machine, id) : null;
        _limit = 100;
        _rendered = [];
        Messages.Children.Clear();
        ShowRequest(null);
        Earlier.IsVisible = Stop.IsVisible = false;
        Send.Content = "Send";
        UpdateActions();
        if (_conversation is not null) Watch();
    }

    private void EarlierClick(object? sender, RoutedEventArgs e)
    {
        _limit += 100;
        Watch();
    }

    private void Watch()
    {
        if (_conversation is null) return;
        _watch?.Cancel();
        _watch = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _ = TrackAsync(ObserveAsync(_conversation, _watch));
    }

    private async Task ObserveAsync(RemoteConversation conversation, CancellationTokenSource watch)
    {
        try
        {
            await foreach (var update in conversation.WatchAsync(_limit, watch.Token))
            {
                if (_watch != watch) return;
                ShowRequest(update.Request);
                Earlier.IsVisible = update.HasEarlier;
                Stop.IsVisible = conversation.CanDrive && conversation.State?.Entry?.ActiveRunId is not null;
                Send.Content = !update.Busy ? "Send" : update.QueuedCount > 0 ? $"Queue ({update.QueuedCount})" : "Queue";
                Render(update.Messages);
            }
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        catch (FleetException error) { if (_watch == watch) Notice.Text = Failure(error.Error.Code); }
        catch (Exception)
        {
            if (_watch == watch) Notice.Text = "Could not read the remote session. Refresh to reconnect.";
        }
        finally
        {
            if (_watch == watch)
            {
                _watch = null;
                Stop.IsVisible = false;
                ShowRequest(null);
            }
            watch.Dispose();
        }
    }

    private void Render(IReadOnlyList<NativeMessage> messages)
    {
        var index = 0;
        while (index < Math.Min(messages.Count, _rendered.Count) && _rendered[index] == messages[index]) index++;
        if (index == _rendered.Count && index == messages.Count) return;
        var height = History.Extent.Height;
        var offset = History.Offset;
        var follow = _rendered.Count == 0 || height - History.Viewport.Height - offset.Y < 36;
        var prepended = _rendered.Count > 0 && messages.Count > _rendered.Count && messages[0] != _rendered[0];
        while (Messages.Children.Count > index) Messages.Children.RemoveAt(Messages.Children.Count - 1);
        for (; index < messages.Count; index++)
        {
            var message = messages[index];
            Control content = message.Role == "Assistant" ? NativeMarkdown.Render(message.Text)
                : new SelectableTextBlock { Text = message.Text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
            var title = new TextBlock { Text = message.Role, FontWeight = FontWeight.SemiBold };
            Messages.Children.Add(new Border
            {
                Classes = { "panel" }, Padding = new Thickness(14),
                Child = new StackPanel { Spacing = 6, Children = { title, content } },
            });
        }
        _rendered = messages;
        if (follow || prepended) Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_rendered, messages)) return;
            if (prepended) History.Offset = new Vector(0, Math.Max(0, offset.Y + History.Extent.Height - height));
            else History.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void ShowRequest(NativeRequest? request)
    {
        if (_request == request) return;
        _request = request;
        Review.IsVisible = request is not null;
        Answers.Children.Clear();
        Answer.Text = "";
        if (request is null) return;
        RequestTitle.Text = $"{_machine?.Machine.Name} · {request.Title}";
        RequestDetail.Text = request.Detail;
        Answer.IsVisible = request.AllowText;
        foreach (var choice in request.Choices) AddButton(choice, () => choice);
        if (request.AllowText) AddButton("Submit", () => Answer.Text ?? "");
        AddButton("Cancel", () => null);

        void AddButton(string label, Func<string?> value)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 390 },
                Margin = new Thickness(0, 0, 6, 5),
            };
            button.Click += (_, _) => _ = RunAsync(async () =>
            {
                if (_request != request) return;
                await request.RespondAsync(value(), Token);
                if (_request == request) ShowRequest(null);
            });
            Answers.Children.Add(button);
        }
    }
}
