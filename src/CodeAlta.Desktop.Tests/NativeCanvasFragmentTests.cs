using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CodeAlta.Desktop.Native;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeCanvasFragmentTests
{
    [TestMethod]
    public Task Actions_UseCurrentNamedValuesAndOnlyTheChosenRadio() => NativeUiTest.RunAsync(() =>
    {
        const string html = """
            <h2>Work</h2>
            <label>Title <input name="title" value="Original"></label>
            <textarea name="body">A &amp; B</textarea>
            <label><input type="checkbox" name="pinned" checked> Pinned</label>
            <label><input type="radio" name="scope" value="all" checked>All</label>
            <label><input type="radio" name="scope" value="mine">Mine</label>
            <select name="priority" data-alta-action="priority.change"><option value="1">Low</option><option value="2">High</option></select>
            <select name="tags" multiple><option value="b" selected>Beta</option><option value="s">Skip</option><option selected>Gamma</option></select>
            <button data-alta-action="notes:save" data-alta-value="work&amp;review" class="alta-primary"><strong>Save</strong></button>
            """;
        List<(string Action, string? Value, Dictionary<string, string> Fields)> calls = [];
        var fragment = CanvasFragment.Render(html, true, (action, value, fields) => calls.Add((action, value, fields)));
        var window = new Window { Content = fragment, Width = 500, Height = 680 };
        window.Show();
        try
        {
            Assert.AreEqual(0, calls.Count);
            var nodes = fragment.GetVisualDescendants().ToArray();
            nodes.OfType<TextBox>().Single(box => box.Text == "Original").Text = "Updated";
            nodes.OfType<CheckBox>().Single().IsChecked = false;
            nodes.OfType<RadioButton>().Last().IsChecked = true;
            nodes.OfType<ComboBox>().Single().SelectedIndex = 1;
            var changed = calls.Single();
            Assert.AreEqual("priority.change", changed.Action);
            Assert.IsNull(changed.Value);
            Assert.AreEqual("2", changed.Fields["priority"]);
            var save = nodes.OfType<Button>().Single(button => button.Content is TextBlock { Text: "Save" });
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(2, calls.Count);
            var call = calls[1];
            Assert.AreEqual("notes:save", call.Action);
            Assert.AreEqual("work&review", call.Value);
            Assert.AreEqual(6, call.Fields.Count);
            Assert.AreEqual("Updated", call.Fields["title"]);
            Assert.AreEqual("A & B", call.Fields["body"]);
            Assert.AreEqual("false", call.Fields["pinned"]);
            Assert.AreEqual("mine", call.Fields["scope"]);
            Assert.AreEqual("b,Gamma", call.Fields["tags"]);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task UntrustedMarkup_CannotActivateCommandsOrIncludeHiddenAndSensitiveFields() => NativeUiTest.RunAsync(() =>
    {
        const string html = """
            <script>private script</script><style>private style</style>
            <iframe src="https://invalid.example/">private frame</iframe>
            <img src="https://invalid.example/photo" onerror="bad()">
            <svg><text>private svg</text></svg>
            <a href="javascript:bad()">Visible text</a>
            <button data-alta-command="unsafe" data-alta-action="wrong">private command</button>
            <button data-alta-action="bad action">Invalid</button>
            <button data-alta-action="disabled" disabled>Disabled</button>
            <input type="PASSWORD" name="secret" value="private password">
            <input type="hidden" name="hidden" value="private value">
            <fieldset disabled><input name="inherited" value="disabled"></fieldset>
            <div hidden><input name="hiddenParent" value="private nested"></div>
            <input name="1invalid" value="malformed">
            <input name="note" readonly value="visible">
            <button onclick="bad()" data-alta-action="ok">Allow<script>private nested script</script></button>
            """;
        var calls = new List<string>();
        var fragment = CanvasFragment.Render(html, true, (action, _, fields) =>
        {
            calls.Add(action);
            Assert.AreEqual("visible", fields.Single().Value);
            Assert.AreEqual("note", fields.Single().Key);
        });
        var window = new Window { Content = fragment };
        window.Show();
        try
        {
            var nodes = fragment.GetVisualDescendants().ToArray();
            Assert.IsFalse(nodes.OfType<Image>().Any());
            Assert.IsFalse(nodes.OfType<TextBlock>().Any(label => label.Text?.Contains("private", StringComparison.Ordinal) == true));
            Assert.IsFalse(nodes.OfType<TextBox>().Any(box => box.Text?.Contains("private", StringComparison.Ordinal) == true));
            Assert.IsTrue(nodes.OfType<TextBlock>().Any(label => label.Text == "Visible text"));
            foreach (var button in nodes.OfType<Button>().Where(b => b.Content is TextBlock))
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CollectionAssert.AreEqual(new[] { "ok" }, calls);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task StaticAndOversizedFragments_CannotInvokeOrBuildUnboundedControls() => NativeUiTest.RunAsync(() =>
    {
        static void Never(string action, string? value, Dictionary<string, string> fields) => Assert.Fail("Unexpected callback.");
        var fragment = CanvasFragment.Render("<button data-alta-action='run'>Run</button>", false, Never);
        var button = ((StackPanel)fragment).Children.OfType<Button>().Single();
        Assert.IsFalse(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        foreach (var html in new[] { new string('a', 256 * 1024 + 1), string.Concat(Enumerable.Repeat("<div>", 30)), string.Concat(Enumerable.Repeat("<input>", 2050)) })
            Assert.IsInstanceOfType<TextBlock>(CanvasFragment.Render(html, true, Never));

        var many = string.Concat(Enumerable.Range(0, 130).Select(i => $"<input name='field{i}' value='{i}'>"));
        Dictionary<string, string>? submitted = null;
        var fields = CanvasFragment.Render(many + "<button data-alta-action='go'>Go</button>", true, (_, _, values) => submitted = values);
        ((StackPanel)fields).Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.IsNotNull(submitted);
        Assert.AreEqual(128, submitted.Count);
        Assert.IsFalse(submitted.ContainsKey("field128"));
        return Task.CompletedTask;
    });
}
