using Avalonia.Controls;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Native;

internal sealed partial class NativeServerAdmin
{
    private static readonly string[] ProviderTypes =
        ["anthropic", "openai-responses", "openai-chat", "azure-openai", "google-genai", "mistral", "xai"];

    internal static void VerifySharedProvider(FleetAccessOverview access, AccessTarget owner, string id, string? endpoint)
    {
        if (!IdentityOwners(access).Contains(owner)) throw new NativeServerException("This provider requires a team you manage or organization access.");
        if (id.Length is < 1 or > 64 || id[0] == '-' || id[^1] == '-' || id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new NativeServerException("Use lowercase letters, digits and internal hyphens for the provider ID.");
        if (access.Providers.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)))
            throw new NativeServerException("That provider ID already exists. Choose a unique ID.");
        if (endpoint != null && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || address.Scheme != "https" ||
            address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0))
            throw new NativeServerException("Use an HTTPS provider endpoint without credentials, query parameters or fragments.");
    }

    private void AddSharedProviders(List<LibraryEntry> rows, FleetAccessOverview access)
    {
        var owners = IdentityOwners(access);
        rows.Add(Row("Shared providers", $"{access.Providers.Length} entries",
            "Team and organization machines receive encrypted copies of provider credentials for unattended work.",
            owners.Length > 0 ? [new("Add provider…", view => AddProviderAsync(view, access, owners))] : []));
        foreach (var provider in access.Providers)
        {
            var detail = $"{provider.Name} · {provider.Id} · {provider.Type}\n\nOwner · {provider.OwnerKind} · {provider.OwnerName}\n\n" +
                $"Models · {Display(provider.Models)}\n\nMachines with a key · {provider.Machines}";
            LibraryAction[] actions = provider.CanManage ? [new("Remove…", async owner =>
            {
                if (await ReviewAsync(owner, "Remove shared provider", "Remove", detail,
                    "Automations using this provider may stop. Revoke the API key with the provider if it should no longer work."))
                    Check((await service.DeleteScopeProviderAsync(new(epoch, Server.Id, provider.Id), owner.Token)).Status);
            })] : [];
            rows.Add(Row(provider.Name, $"{provider.Type} · {provider.OwnerName}", detail, actions));
        }
    }

    private async Task AddProviderAsync(LibraryWindow view, FleetAccessOverview access, AccessTarget[] owners)
    {
        var name = new TextBox { MaxLength = 64 };
        var id = new TextBox { MaxLength = 64 };
        var picker = TargetPicker(owners);
        var type = Choices(ProviderTypes);
        var endpoint = new TextBox();
        var models = new TextBox();
        var key = PrivateField(4096);
        try
        {
            if (!await AskAsync(view, "Shared automation provider", "Review", Field("Name", name), Field("Provider ID for automations", id),
                Field("Owner", picker), Field("Provider type", type), Field("Custom HTTPS endpoint (optional)", endpoint),
                Field("Model IDs, comma separated", models), Field("Account API key", key))) return;
            var target = Target(picker);
            VerifySharedProvider(access, target, Required(id), Value(endpoint));
            var request = new FleetAccessProviderRequest(epoch, Server.Id, Required(id), target.Kind, target.Id ?? "",
                Required(name), Selected(type), Value(endpoint), ListValues(models.Text), Required(key));
            if (request.Models.Length is < 1 or > 50) throw new NativeServerException("Choose 1–50 models.");
            if (!await ReviewAsync(view, "Share account credentials", "Share provider", $"{request.Name} · {request.Id} · {request.Type}",
                $"Endpoint · {request.Endpoint ?? "default"}", $"Models · {Display(request.Models)}",
                $"Owner · {target}", "Every machine assigned to this owner in the signed access document receives a copy of the account key.")) return;
            var latest = await service.AccessAsync(Link, view.Token);
            Check(latest.Status);
            VerifySharedProvider(latest, target, request.Id, request.Endpoint);
            Check((await service.StoreScopeProviderAsync(request, createOnly: true, view.Token)).Status);
        }
        finally { key.Text = ""; }
    }
}
