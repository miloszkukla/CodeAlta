using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using CodeAlta.Browser.Tools;
using CodeAlta.Desktop.Native;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeBrowserWindowTests
{
    [TestMethod]
    public Task Viewport_RoutesInputToThePageAndReleasesTheBrowserOnClose() => NativeUiTest.RunAsync(async () =>
    {
        if (!PagePrinter.IsAvailable) Assert.Inconclusive("An installed Chromium browser is required.");
        using var timeout = new CancellationTokenSource(TestTime.Seconds(45));
        var token = timeout.Token;
        var posted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var site = builder.Build();
        site.MapGet("/", () => Results.Content("""
            <!doctype html>
            <form action="/done"><input style="position:absolute;left:10px;top:10px;width:300px;height:60px" name="entry"></form>
            """, "text/html"));
        site.MapGet("/slow", async () =>
        {
            requested.TrySetResult();
            await resume.Task.WaitAsync(token);
            return Results.Redirect("/");
        });
        site.MapGet("/done", (HttpContext http) =>
        {
            posted.TrySetResult(http.Request.Query["entry"].ToString());
            return Results.Content("<h1>OK</h1>", "text/html");
        });
        await site.StartAsync(token);
        var browser = new NativeBrowser(static () => []);
        var window = new NativeBrowserWindow(browser, site.Urls.Single());
        window.Show();
        try
        {
            var viewport = window.FindControl<Image>("Viewport")!;
            while (viewport.Source is null)
            {
                if (window.FindControl<TextBlock>("Empty")!.Text == "The browser is unavailable")
                    Assert.Fail(window.FindControl<SelectableTextBlock>("Status")!.Text ?? "Browser failed to start.");
                await Task.Delay(20, token);
            }
            var location = window.FindControl<TextBox>("Location")!;
            var original = location.Text;
            void Visit(string url)
            {
                location.Focus();
                location.Text = url;
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            }
            Visit("file:///private.txt");
            Assert.AreEqual(original, location.Text);
            Visit(site.Urls.Single() + "/slow");
            await requested.Task.WaitAsync(token);
            Assert.IsNull(viewport.Source, "An old frame must not remain interactive during navigation.");
            resume.TrySetResult();
            while (viewport.Source is null) await Task.Delay(20, token);
            Assert.AreEqual(original, location.Text);
            var inside = viewport.TranslatePoint(new Point(34, 24), window)!.Value;
            window.MouseMove(inside, RawInputModifiers.None);
            window.MouseDown(inside, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(inside, MouseButton.Left, RawInputModifiers.None);
            Assert.IsTrue(viewport.IsFocused);
            viewport.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "Avalonia" });
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.AreEqual("Avalonia", await posted.Task.WaitAsync(token));
        }
        finally
        {
            resume.TrySetResult();
            await window.ShutDownAsync();
            await site.StopAsync(token);
        }
    });
}
