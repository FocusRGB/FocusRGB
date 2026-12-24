using System.Text.Json;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class PluginConfigurationStoreTests : IDisposable
    {
        private const string SectionsSchema = """
            {"schemaVersion":1,"fields":[{"id":"sections","displayName":"Sections","type":"json","format":"led-sections","default":{}}]}
            """;

        [Fact]
        public void Validate_ChecksSectionMap_WhenFieldUsesLedSections()
        {
            var schema = JsonSerializer.Deserialize<PluginConfigurationSchema>(SectionsSchema, JsonSerializerOptions.Web)!;
            string? Validate(string json) => PluginConfigurationStore.Validate(schema,
                new Dictionary<string, JsonElement> { ["sections"] = JsonElement.Parse(json) });
            const string row = """{"id":"a","start":0,"count":2}""";
            string Map(string device, string rows) => "{\"" + device + "\":[" + rows + "]}";
            Assert.Null(Validate("{}"));
            Assert.Null(Validate(Map(new string('x', 128),
                """{"id":"A._:-9","start":2,"count":2147483645},""" + row)));
            Assert.Null(Validate(Map("x", row.Replace("\"a\"", $"\"{new string('a', 64)}\""))));
            Assert.Null(Validate("{" + new string(' ', 8190) + "}"));
            Assert.NotNull(Validate("{" + new string(' ', 8191) + "}"));
            foreach (var device in new[] { "", " ", "a\\n", "a\\u202e", "a\\udb40\\udc01", new string('a', 129) })
            {
                Assert.NotNull(Validate(Map(device, row)));
            }
            Assert.NotNull(Validate("[]"));
            Assert.NotNull(Validate("""{"x":null}"""));
            Assert.NotNull(Validate(Map("x", row).TrimEnd('}') + "," + Map("x", row).TrimStart('{')));
            foreach (var invalid in new[]
            {
                "", "null", "1", "{}", row + "," + row,
                """{"id":"a","count":1}""",
                """{"id":"a","start":0,"count":1,"extra":null}""",
                """{"id":"a","id":"b","start":0,"count":1}""",
                """{"id":null,"start":0,"count":1}""",
                row.Replace("\"a\"", "\"\""), row.Replace("\"a\"", "\"a b\""),
                row.Replace("\"a\"", $"\"{new string('a', 65)}\""),
                row.Replace("0", "-1"), row.Replace("2", "0"), row.Replace("2", "1.5"),
                row.Replace("2", "\"1\""), row.Replace("0", "2147483646"), row.Replace("2", "2147483648"),
                row + """,{"id":"b","start":1,"count":1}""",
                string.Join(",", Enumerable.Range(0, 65).Select(i => JsonSerializer.Serialize(new { id = $"a{i}", start = i, count = 1 })))
            })
            {
                Assert.NotNull(Validate(Map("x", invalid)));
            }
        }

        [Fact]
        public void Load_RestoresDefaultWithNotice_WhenSavedSectionsAreInvalid()
        {
            var package = Directory.CreateDirectory(Path.Combine(_temporaryDirectory.Path, "example"));
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), SectionsSchema);
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SettingsFileName), """{"sections":{"desk":[]}}""");
            using var store = new PluginConfigurationStore(_temporaryDirectory.Path, _temporaryDirectory.Path);
            var loaded = store.Load("example");
            Assert.Contains("sections", Assert.Single(loaded.Notices), StringComparison.Ordinal);
            Assert.Empty(loaded.Values!["sections"].EnumerateObject());
        }

        [Fact]
        public async Task SaveAsync_PreservesSections_WhenIndentationWouldExceedFieldLimit()
        {
            var package = Directory.CreateDirectory(Path.Combine(_temporaryDirectory.Path, "example"));
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), SectionsSchema);
            using var store = new PluginConfigurationStore(_temporaryDirectory.Path, _temporaryDirectory.Path);
            var schema = store.Load("example").Schema!;
            var rows = Enumerable.Range(0, 64).Select(i => new { id = $"s{i}", start = i, count = 1 });
            var map = JsonSerializer.SerializeToElement(new { first = rows, second = rows, third = rows });
            Assert.InRange(map.GetRawText().Length, 6500, 8192);
            var values = new Dictionary<string, JsonElement> { ["sections"] = map };
            Assert.Null(await store.SaveAsync("example", schema, values, TestContext.Current.CancellationToken));

            var loaded = store.Load("example");
            Assert.Empty(loaded.Notices);
            Assert.True(JsonElement.DeepEquals(map, loaded.Values!["sections"]));
        }

        [Fact]
        public void Load_RejectsInvalidControlsAndReferences_WhenSchemaIsExtended()
        {
            var package = Directory.CreateDirectory(Path.Combine(_temporaryDirectory.Path, "example"));
            using var store = new PluginConfigurationStore(_temporaryDirectory.Path, _temporaryDirectory.Path);
            const string reference = """{"type":"field","id":"a"}""";
            var nested = reference;
            for (var depth = 1; depth <= 4; depth++)
            {
                nested = $$"""{"type":"section","title":"Group","items":[{{nested}}]}""";
            }
            void Reject(string field, string layout = reference)
            {
                File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName),
                    $$"""{"schemaVersion":1,"fields":[{"id":"a","displayName":"A",{{field}}}],"layout":[{{layout}}]}""");
                Assert.False(store.CanConfigure("example"), field + layout);
            }
            const string text = """ "type":"string","default":"bad" """;
            Reject(text + ""","options":null""");
            Reject(text + ""","visibleWhen":null""");
            foreach (var invalid in new[]
            {
                """ "selectedDevice":"bad.id" """, """ "selectedDevice":"-bad" """, """ "selectedDevice":null """,
                """ "visibleWhen":{"field":"missing","equals":true} """,
                """ "inset":{"x":0.2,"y":0,"width":0.9,"height":1} """,
                """ "inset":{"x":0,"y":0,"width":1,"height":0} """,
                """ "inset":{"x":0,"width":1,"height":1} """,
                $"\"title\":\"{new string('a', 129)}\"", $"\"description\":\"{new string('a', 513)}\"",
                $"\"selectedDevice\":\"{new string('a', 65)}\""
            })
            {
                Reject(text, $$"""{{reference}},{"type":"device-view",{{invalid}}}""");
            }
            Reject(text, $$"""{"type":"section","title":"A","selectedDevice":"BAD","items":[{{reference}}]}""");
            Reject(text, nested);
            Reject(text, "");
            Reject(text, reference + "," + reference);
            Reject(text, """{"type":"field","id":"missing"}""");
            Reject(text, string.Join(",", Enumerable.Repeat("""{"type":"divider"}""", 128)) + "," + reference);
            Reject(text, $$"""{"type":"section","visibleWhen":{"field":"a","equals":"bad"},"title":"A","items":[{{reference}}]}""");
            Reject(text + ""","format":"color" """);
            Reject(text + ""","format":"led-sections" """);
            Reject(text + ""","format":"loopback-url" """);
            Reject(text + ""","options":[{"value":"bad"},{"value":"bad"}]""");
            Reject(text + ""","options":[{"value":1}]""");
            Reject(text + ""","options":[{"value":"good"}]""");
            Reject(text + ""","visibleWhen":{"field":"unknown","equals":1}""");
            Reject(text + ""","visibleWhen":{"field":"a","equals":"bad"}""");
            Reject(text + ""","visibleWhen":{"field":"b","equals":true}},{"id":"b","displayName":"B","type":"boolean","default":true,"visibleWhen":{"field":"a","equals":"bad"}""",
                reference + """,{"type":"field","id":"b"}""");
            Reject(""" "type":"number","default":1,"format":"slider" """);
            Reject(""" "type":"integer","default":1,"format":"slider","minimum":0,"maximum":2,"step":0 """);
        }

        [Theory]
        [InlineData("{\"port\":4567}", 4567)]
        [InlineData("{\"port\":\"invalid\"}", 3000)]
        [InlineData("{broken", 3000)]
        public void DetectedDefaults_AreValidatedAndSavedValuesAlwaysWin(string defaultsJson, int expected)
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName), SchemaJson());
            File.WriteAllText(Path.Combine(data, "example", PluginConfigurationStore.DefaultsFileName), defaultsJson);
            using var store = new PluginConfigurationStore(packages, data);
            var loaded = store.Load("example");
            Assert.True(loaded.IsSuccess, loaded.Error);
            Assert.Equal(expected, loaded.Values!["port"].GetInt32());
            Assert.Equal(expected, loaded.DefaultValues!["port"].GetInt32());
            File.WriteAllText(Path.Combine(data, "example", PluginConfigurationStore.SettingsFileName), "{\"port\":5000}");
            Assert.Equal(5000, store.Load("example").Values!["port"].GetInt32());
            Assert.Equal(expected, store.Load("example").DefaultValues!["port"].GetInt32());
        }

        [Fact]
        public async Task SaveAsync_OmitsReadOnlyValues_WhenSavedSettingsAreStale()
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "data");
            var package = Directory.CreateDirectory(Path.Combine(packages, "example"));
            var directory = Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(package.FullName, PluginConfigurationStore.SchemaFileName), """
                {"schemaVersion":1,"fields":[
                  {"id":"url","displayName":"URL","type":"string","readOnly":true,"default":"offline"},
                  {"id":"port","displayName":"Port","type":"integer","default":3000}
                ]}
                """);
            var path = Path.Combine(directory.FullName, PluginConfigurationStore.SettingsFileName);
            File.WriteAllText(path, """{"url":"stale","port":5000}""");
            using var store = new PluginConfigurationStore(packages, data);
            Assert.Equal("offline", store.Load("example").Values!["url"].GetString());

            File.WriteAllText(Path.Combine(directory.FullName, PluginConfigurationStore.DefaultsFileName),
                """{"url":"live","port":4000}""");
            var loaded = store.Load("example");
            Assert.Empty(loaded.Notices);
            Assert.Equal("live", loaded.Values!["url"].GetString());
            Assert.Equal(5000, loaded.Values["port"].GetInt32());
            Assert.Null(PluginConfigurationStore.Validate(loaded.Schema!,
                new Dictionary<string, JsonElement> { ["port"] = loaded.Values["port"] }));
            Assert.Null(await store.SaveAsync("example", loaded.Schema!, loaded.Values, TestContext.Current.CancellationToken));
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            var setting = Assert.Single(saved.RootElement.EnumerateObject());
            Assert.Equal("port", setting.Name);
            Assert.Equal(5000, setting.Value.GetInt32());
        }

        [Theory]
        [InlineData("directory-list", "json", "[]", true)]
        [InlineData("directory-list", "json", "[123]", false)]
        [InlineData("directory-list", "string", "\"path\"", false)]
        [InlineData("directory", "string", "\"\"", true)]
        [InlineData("unknown", "string", "\"\"", true)]
        public void FolderFormats_ValidateTypeAndListShape(string format, string type, string defaultJson, bool valid)
        {
            var schema = new PluginConfigurationSchema
            {
                SchemaVersion = 1,
                Fields = [new PluginConfigurationField
                {
                    Id = "folders", DisplayName = "Folders", Type = type, Format = format,
                    Default = JsonDocument.Parse(defaultJson).RootElement.Clone()
                }]
            };
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName),
                JsonSerializer.Serialize(schema, JsonSerializerOptions.Web));
            using var store = new PluginConfigurationStore(packages, Path.Combine(_temporaryDirectory.Path, "data"));
            Assert.Equal(valid, store.Load("example").IsSuccess);
        }

        private readonly TempDirectory _temporaryDirectory = new(nameof(PluginConfigurationStoreTests));

        [Fact]
        public async Task SaveAsync_PersistsValidatedOpaqueValues_WithoutChangingPackage()
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            var package = Path.Combine(packages, "example");
            Directory.CreateDirectory(package);
            var schemaJson = SchemaJson();
            File.WriteAllText(Path.Combine(package, PluginConfigurationStore.SchemaFileName), schemaJson);
            using var store = new PluginConfigurationStore(packages, data);
            var loaded = store.Load("example");

            Assert.True(loaded.IsSuccess, loaded.Error);
            var values = loaded.Values!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            values["port"] = JsonSerializer.SerializeToElement(4567);
            values["enabled"] = JsonSerializer.SerializeToElement(false);

            Assert.Null(await store.SaveAsync(
                "example", loaded.Schema!, values, TestContext.Current.CancellationToken));
            var reloaded = store.Load("example");
            Assert.Equal(4567, reloaded.Values!["port"].GetInt32());
            Assert.False(reloaded.Values["enabled"].GetBoolean());
            Assert.Equal(schemaJson,
                File.ReadAllText(Path.Combine(package, PluginConfigurationStore.SchemaFileName)));
        }

        [Fact]
        public void CanConfigure_RejectsInvalidOrMissingSchema()
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var package = Path.Combine(packages, "example");
            Directory.CreateDirectory(package);
            using var store = new PluginConfigurationStore(
                packages, Path.Combine(_temporaryDirectory.Path, "plugin-data"));
            Assert.False(store.CanConfigure("example"));

            File.WriteAllText(Path.Combine(package, PluginConfigurationStore.SchemaFileName),
                """{"schemaVersion":1,"fields":[{"id":"port","displayName":"Port","type":"integer","default":"bad"}]}""");

            Assert.False(store.CanConfigure("example"));
        }

        [Fact]
        public void Load_DropsObsoleteValuesAndKeepsValidFields()
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName), SchemaJson());
            File.WriteAllText(Path.Combine(data, "example", PluginConfigurationStore.SettingsFileName),
                """{"port":3000,"enabled":true,"unexpected":"value"}""");
            using var store = new PluginConfigurationStore(packages, data);

            var result = store.Load("example");

            Assert.True(result.IsSuccess, result.Error);
            Assert.False(result.Values!.ContainsKey("unexpected"));
            Assert.Equal(3000, result.Values["port"].GetInt32());
            Assert.Single(result.Notices);
        }

        [Theory]
        [InlineData("\"not-a-port\"")]
        [InlineData("999999")]
        public async Task Load_RepairsInvalidSavedValuesAndAllowsResaving(string invalidPort)
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName), SchemaJson());
            var savedPath = Path.Combine(data, "example", PluginConfigurationStore.SettingsFileName);
            var savedJson = "{\"port\":" + invalidPort + ",\"enabled\":false}";
            File.WriteAllText(savedPath, savedJson);
            using var store = new PluginConfigurationStore(packages, data);

            var loaded = store.Load("example");

            Assert.True(loaded.IsSuccess, loaded.Error);
            Assert.Equal(3000, loaded.Values!["port"].GetInt32());
            Assert.False(loaded.Values["enabled"].GetBoolean());
            Assert.Single(loaded.Notices);
            Assert.Equal(savedJson, File.ReadAllText(savedPath));
            Assert.Null(await store.SaveAsync("example", loaded.Schema!, loaded.Values,
                TestContext.Current.CancellationToken));
            Assert.Empty(store.Load("example").Notices);
        }

        [Theory]
        [InlineData("{\"schemaVersion\":1,\"fields\":null}")]
        [InlineData("{\"schemaVersion\":1,\"fields\":[null]}")]
        [InlineData("{\"schemaVersion\":1,\"fields\":[{\"id\":null,\"displayName\":\"Name\",\"type\":\"string\",\"default\":\"\"}]}")]
        public void CanConfigure_RejectsNullSchemaMembersWithoutThrowing(string json)
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName), json);
            using var store = new PluginConfigurationStore(packages, Path.Combine(_temporaryDirectory.Path, "data"));

            Assert.False(store.CanConfigure("example"));
        }

        [Theory]
        [InlineData("steamRoot", true)]
        [InlineData("extraLibraryFolders", true)]
        [InlineData("../escape", false)]
        [InlineData("bad\u202eName", false)]
        public void CanConfigure_ValidatesFieldIdsSeparatelyFromPackageIds(string field, bool valid)
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var package = Path.Combine(packages, "example");
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, PluginConfigurationStore.SchemaFileName), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                fields = new[] { new { id = field, displayName = "Path", type = "string", @default = "" } }
            }));
            using var store = new PluginConfigurationStore(packages, Path.Combine(_temporaryDirectory.Path, "data"));

            Assert.Equal(valid, store.CanConfigure("example"));
            Assert.Throws<ArgumentException>(() => store.CanConfigure("Example"));
        }

        [Theory]
        [InlineData("{broken")]
        [InlineData("null")]
        [InlineData("[]")]
        [InlineData("oversized")]
        public async Task Load_ArchivesInvalidDocumentAndOpensDefaults_WithoutReplacingOriginalUntilSave(string document)
        {
            var packages = Path.Combine(_temporaryDirectory.Path, "plugins");
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            Directory.CreateDirectory(Path.Combine(packages, "example"));
            Directory.CreateDirectory(Path.Combine(data, "example"));
            File.WriteAllText(Path.Combine(packages, "example", PluginConfigurationStore.SchemaFileName), SchemaJson());
            var path = Path.Combine(data, "example", PluginConfigurationStore.SettingsFileName);
            var original = document == "oversized" ? new string(' ', 1024 * 1024 + 1) : document;
            await File.WriteAllTextAsync(path, original, TestContext.Current.CancellationToken);
            var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            using var store = new PluginConfigurationStore(packages, data);

            var loaded = store.Load("example");

            Assert.True(loaded.IsSuccess, loaded.Error);
            Assert.True(store.CanConfigure("example"));
            Assert.Equal(3000, loaded.Values!["port"].GetInt32());
            Assert.True(loaded.Values["enabled"].GetBoolean());
            Assert.Contains("Cancel", Assert.Single(loaded.Notices), StringComparison.Ordinal);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            var archive = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "settings.json.corrupt-*"));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken));

            Assert.Null(await store.SaveAsync("example", loaded.Schema!, loaded.Values, TestContext.Current.CancellationToken));

            Assert.Empty(store.Load("example").Notices);
            Assert.Equal(3000, store.Load("example").Values!["port"].GetInt32());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken));
        }

        public void Dispose() => _temporaryDirectory.Dispose();

        internal static string SchemaJson() =>
            """{"schemaVersion":1,"description":"Example settings","fields":[{"id":"port","displayName":"Port","description":"Loopback port","type":"integer","default":3000,"minimum":1,"maximum":65535},{"id":"enabled","displayName":"Enabled","type":"boolean","default":true}]}""";
    }
}
