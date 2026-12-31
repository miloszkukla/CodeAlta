using System.Net;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Tools;
using CodeAlta.Desktop.Native;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class NativeBrowserTests
{
    [TestMethod]
    public void Address_GuardsCodeAltaPortsAndRejectsNonWebDocumentsAndCredentials()
    {
        var ports = new List<int> { 52311 };
        var browser = new NativeBrowser(() => ports);
        Assert.AreEqual("http://localhost:5173/", browser.Address("localhost:5173").AbsoluteUri);
        Assert.AreEqual("about:blank", browser.Address("about:blank").AbsoluteUri);
        Assert.ThrowsExactly<InvalidOperationException>(() => browser.Address("file:///tmp/index.html"));
        Assert.ThrowsExactly<InvalidOperationException>(() => browser.Address("http://user:pass@127.0.0.1:8000/"));
        Assert.ThrowsExactly<InvalidOperationException>(() => browser.Address("localhost:52311"));
        foreach (var address in new[] { "http://127.0.0.1:52311/", "http://[::1]:52311/", "http://app.localhost:52311/" })
        {
            foreach (var kind in new[] { BrowserRequestKind.Page, BrowserRequestKind.Frame, BrowserRequestKind.Resource })
                Assert.IsNotNull(browser.Refusal(new Uri(address), kind));
        }
        ports.Add(5173);
        Assert.ThrowsExactly<InvalidOperationException>(() => browser.Address("localhost:5173"));
    }

    [TestMethod]
    public async Task IsolatedBrowser_LoadsClicksTypesCapturesAndSubmitsALoopbackForm()
    {
        if (!PagePrinter.IsAvailable) Assert.Inconclusive("No Chromium browser is installed on this computer.");
        using var timeout = new CancellationTokenSource(TestTime.Seconds(60));
        var token = timeout.Token;
        var submitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        await using var site = builder.Build();
        site.MapGet("/", () => Results.Content("""
            <!doctype html>
            <title>Native browser fixture</title>
            <style>
              input,button { position:absolute; left:20px; width:240px; height:40px; }
              input { top:20px } button { top:90px }
            </style>
            <form method="get" action="/done"><input name="draft"><button>Submit</button></form>
            """, "text/html"));
        site.MapGet("/done", (HttpContext request) =>
        {
            submitted.TrySetResult(request.Request.Query["draft"].ToString());
            return Results.Content("<title>Received</title>", "text/html");
        });
        await site.StartAsync(token);
        var browser = new NativeBrowser(static () => []);
        await browser.RunAsync(async context =>
        {
            var port = browser.ReservedPorts().Single();
            Assert.ThrowsExactly<InvalidOperationException>(() => browser.Address($"127.0.0.1:{port}"));
            var page = await context.NewPageAsync(false, token);
            await page.EmulateAsync(new() { Viewport = (640, 480, 1, false, false, false) }, token);
            var address = browser.Address(site.Urls.Single());
            await page.NavigateAsync(address.AbsoluteUri, TestTime.Seconds(15), token);
            await page.ClickAsync(BrowserPoint.OfPage(page.MainFrame, 50, 40), 1, token);
            await page.InsertTextAsync("native browser 42", token);
            var capture = await page.ScreenshotAsync(new ScreenshotRequest { Format = "jpeg", Quality = 88 }, token);
            Assert.IsTrue(capture.Length > 512 && capture[0] == 0xff && capture[1] == 0xd8);
            await page.ClickAsync(BrowserPoint.OfPage(page.MainFrame, 50, 110), 1, token);
            Assert.AreEqual("native browser 42", await submitted.Task.WaitAsync(token));
        }, token);
        await site.StopAsync(token);
    }
}
