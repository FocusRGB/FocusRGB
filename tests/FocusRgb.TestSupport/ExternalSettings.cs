using System.Text.Json.Nodes;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Persistence;

namespace FocusRgb.TestSupport
{
    public static class ExternalSettings
    {
        public static async Task SeedAsync(LocalStateStore store, CancellationToken token)
        {
            var result = await store.SaveSettingsAsync(Create(), token);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException(result.Error?.Message);
            }
        }

        public static SettingsDocument Create()
        {
            var root = JsonNode.Parse(SettingsJson.Serialize(SettingsJson.LoadDefaults().Settings!))!;
            root["application"]!["lightingSource"] = "external";
            foreach (var profile in root["profiles"]!.AsArray())
            {
                profile!.AsObject().Remove("builtIn");
                var effect = profile["id"]!.GetValue<string>() switch
                {
                    "music" => "Logarithmic Visualizer",
                    "movie" => "Screen Ambience",
                    _ => "Aurora"
                };
                profile["bindings"] = JsonNode.Parse($$"""
                    [{
                      "id": "main", "plugin": "signalrgb", "renderingAuthority": "provider",
                      "deviceScope": { "kind": "provider-managed" },
                      "effect": { "displayName": "{{effect}}" }
                    }]
                    """);
            }
            return SettingsJson.Load(root.ToJsonString()).Settings!;
        }
    }
}
