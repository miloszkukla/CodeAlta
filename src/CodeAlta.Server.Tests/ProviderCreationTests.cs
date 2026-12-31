using System.Net;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Fleet.Server;
using CodeAlta.Server.Storage;

namespace CodeAlta.Server.Tests;

[TestClass]
public sealed class ProviderCreationTests
{
    [TestMethod]
    public async Task CreationRejectsEvenANewerVersionAndLeavesTheOriginalMachineCopyIntact()
    {
        await using var server = await ServerFixture.StartAsync();
        using var root = new TempDirectory();
        using var identity = DeviceIdentity.LoadOrCreate(root.Path);
        using var owner = TestDevice.From(identity);
        using var node = new TestDevice("Build machine");
        var (setup, machine) = await server.SetUpWithNodeAsync(owner, node);
        var transfer = (await server.SendAsync(owner, HttpMethod.Post, "/api/v1/transfers",
            new OfferTransferRequest(FleetResourceKinds.Machine, machine.Id, FleetPrincipalKinds.Organization, setup.Organization.Id))).Read<TransferDto>();
        var accepted = await server.SendAsync(owner, HttpMethod.Post, $"/api/v1/transfers/{transfer.Id}/accept");
        Assert.AreEqual(HttpStatusCode.OK, accepted.Status, accepted.Body.ToString());

        using var client = new FleetServerClient(server.BaseAddress, identity);
        var request = new PutScopeProviderRequest("organization", setup.Organization.Id, "One", "anthropic", null, ["model"], 100,
            "original", [new(machine.Id, "first-copy")]);
        var created = await client.CreateScopeProviderAsync("gateway", request);
        Assert.AreEqual(100L, created.Version);
        var replacement = request with { Name = "Two", Version = 300, Sealed = "replacement", Wraps = [new(machine.Id, "second-copy")] };
        var error = await Assert.ThrowsExactlyAsync<FleetServerException>(() => client.CreateScopeProviderAsync("gateway", replacement));
        Assert.AreEqual((HttpStatusCode.Conflict, CoordinatorErrorCodes.AccessConflict), (error.Status, error.Code));
        var held = (await server.SendAsync(node, HttpMethod.Get, "/api/v1/provider-keys")).Read<AccessListDto<ScopeProviderKeyDto>>().Items.Single();
        Assert.AreEqual(("One", 100L, "original", "first-copy"), (held.Provider.Name, held.Provider.Version, held.Sealed, held.Wrapped));
        var audit = (await server.SendAsync(owner, HttpMethod.Get, "/api/v1/audit?limit=500")).Read<ListResponse<AuditRecordDto>>().Items;
        CollectionAssert.AreEquivalent(new[] { AuditEntry.Success, CoordinatorErrorCodes.AccessConflict },
            audit.Where(a => a.Action == "provider.create").Select(a => a.Result).ToArray());

        // Older clients intentionally replace the key via PUT.
        var updated = await client.PutScopeProviderAsync("gateway", replacement);
        Assert.AreEqual(("Two", 300L), (updated.Name, updated.Version));
        held = (await server.SendAsync(node, HttpMethod.Get, "/api/v1/provider-keys")).Read<AccessListDto<ScopeProviderKeyDto>>().Items.Single();
        Assert.AreEqual(("replacement", "second-copy"), (held.Sealed, held.Wrapped));
    }

    [TestMethod]
    public async Task UnsupportedCreationDoesNotRetryWithAnUpsert()
    {
        using var root = new TempDirectory();
        using var identity = DeviceIdentity.LoadOrCreate(root.Path);
        using var handler = new LegacyServer();
        using var client = new FleetServerClient(new Uri("https://server.invalid"), identity, handler);
        var request = new PutScopeProviderRequest("team", "team1", "Gateway", "anthropic", null, ["model"], 2,
            "test", [new("machine1", "copy")]);
        var error = await Assert.ThrowsExactlyAsync<FleetServerException>(() => client.CreateScopeProviderAsync("test", request));
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, error.Status);
        Assert.AreEqual(HttpMethod.Post, handler.Calls.Single());
    }

    private sealed class LegacyServer : HttpMessageHandler
    {
        public List<HttpMethod> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("/api/v1/providers/test", request.RequestUri!.AbsolutePath);
            Calls.Add(request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        }
    }
}
