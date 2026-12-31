using Avalonia.Interactivity;

namespace CodeAlta.Desktop.Native;

internal sealed partial class WorkspacePane
{
    private void DictationClick(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_current is not { Sending: false, Archiving: false } tab) return;
        SavePrompt();
        var original = tab.Prompt;
        var caret = Prompt.CaretIndex;
        var text = await Services.Speech.ShowAsync(_window);
        if (string.IsNullOrWhiteSpace(text) || !_tabs.Contains(tab)) return;
        var draft = tab == _current ? Prompt.Text ?? "" : tab.Prompt;
        if (draft != original) caret = draft.Length;
        (tab.Prompt, caret) = InsertTranscript(draft, caret, text);
        if (_current != tab) return;
        Prompt.Text = tab.Prompt;
        Prompt.CaretIndex = caret;
        Prompt.Focus();
    });

    internal static (string Draft, int Caret) InsertTranscript(string draft, int caret, string text)
    {
        caret = Math.Clamp(caret, 0, draft.Length);
        if (caret > 0 && !char.IsWhiteSpace(draft[caret - 1])) text = " " + text;
        if (caret < draft.Length && !char.IsWhiteSpace(draft[caret]) && !char.IsPunctuation(draft[caret])) text += " ";
        return (draft.Insert(caret, text), caret + text.Length);
    }
}
