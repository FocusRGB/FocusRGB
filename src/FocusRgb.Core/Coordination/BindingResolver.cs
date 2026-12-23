using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Selection;

namespace FocusRgb.Core.Coordination
{
    internal static class BindingResolver
    {
        internal static async Task<ResolvedResource> ResolveAsync(IPluginOutputGateway gateway,
            string pluginId,
            string kind,
            ResourceReference resource,
            CancellationToken cancellationToken)
        {
            if (resource.ResourceId is not null)
            {
                return ResolvedResource.Ok(new PluginResourceReference
                {
                    ResourceId = resource.ResourceId,
                    DisplayName = resource.DisplayName!
                });
            }

            var catalog = await gateway.ListCatalogAsync(pluginId, kind, cancellationToken).ConfigureAwait(false);
            if (!catalog.IsSuccess)
                return ResolvedResource.Fail(catalog.ErrorCode!, catalog.ErrorMessage!);
            if (catalog.Value!.Support != "supported")
                return ResolvedResource.Fail("capability-unsupported", $"The plugin does not provide a {kind} catalog.");
            var matches = catalog.Value.Items
                .Where(item => item.DisplayName == resource.DisplayName)
                .ToList();
            if (matches.Count != 1)
                return ResolvedResource.Fail(matches.Count == 0 ? "resource-not-found" : "resource-ambiguous", matches.Count == 0
                    ? $"{kind} '{resource.DisplayName}' was not found."
                    : $"{kind} '{resource.DisplayName}' is ambiguous.");
            var match = matches[0];
            if (!match.Available)
                return ResolvedResource.Fail(
                    match.Reason?.Code ?? "resource-not-found",
                    match.Reason?.Message ?? $"{kind} '{resource.DisplayName}' is unavailable.");
            return ResolvedResource.Ok(new PluginResourceReference
            {
                ResourceId = match.ResourceId,
                DisplayName = match.DisplayName
            });
        }

        internal static bool Supports(IReadOnlyList<PluginCapability> capabilities, string id) =>
            capabilities.Any(capability => capability.Id == id && capability.Support is "supported" or "unverified");

        internal static List<string> ScopeKeys(BindingSettings binding) =>
            binding.DeviceScope!.Kind == "provider-managed"
                ? ["provider-managed"]
                : binding.DeviceScope.DeviceIds!.Select(id => "device:" + id).ToList();

        internal static bool ScopesOverlap(IReadOnlyList<string> current, IReadOnlyList<string> incoming) =>
            current.Contains("provider-managed", StringComparer.Ordinal)
            || incoming.Contains("provider-managed", StringComparer.Ordinal)
            || current.Intersect(incoming, StringComparer.Ordinal).Any();

        internal sealed class ResolvedResource
        {
            public bool IsSuccess => Value is not null;
            public PluginResourceReference? Value { get; private init; }
            public string? ErrorCode { get; private init; }
            public string? ErrorMessage { get; private init; }
            public static ResolvedResource Ok(PluginResourceReference value) => new() { Value = value };
            public static ResolvedResource Fail(string code, string message) => new()
            {
                ErrorCode = code,
                ErrorMessage = message
            };
        }
    }
}
