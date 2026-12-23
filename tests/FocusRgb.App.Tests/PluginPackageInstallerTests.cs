using System.IO.Compression;
using System.Text.Json;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.Plugins.Runtime;
using FocusRgb.Core.Protocol;
using FocusRgb.TestSupport;

namespace FocusRgb.App.Tests
{
    public sealed class PluginPackageInstallerTests : IDisposable
    {
        private static readonly string[] OperatingSystems = [CurrentOperatingSystem()];
        private static readonly string[] Architectures =
            [System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()];
        private static readonly string[] Roles = ["output"];
        private readonly TempDirectory _temporaryDirectory = new(nameof(PluginPackageInstallerTests));
        private string PackagesDirectory => Path.Combine(_temporaryDirectory.Path, "plugins");

        [Fact]
        public async Task InspectAsync_ReturnsManifestAndHash_WithoutCreatingPluginFiles()
        {
            var archive = CreatePackage();
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.InspectAsync(
                archive, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal("fake-output", result.Manifest!.Id);
            Assert.Matches("^[0-9a-f]{64}$", result.Sha256!);
            Assert.Null(result.StagedPackage);
            Assert.False(Directory.Exists(PackagesDirectory));
        }

        [Fact]
        public async Task StageAsync_RejectsChecksumMismatch_WithoutChangingInstalledPackage()
        {
            var archive = CreatePackage();
            var installed = Path.Combine(PackagesDirectory, "fake-output");
            Directory.CreateDirectory(installed);
            File.WriteAllText(Path.Combine(installed, "old.txt"), "old");
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageAsync(
                archive, "fake-output", new string('0', 64), cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("checksum-mismatch", result.ErrorCode);
            Assert.True(File.Exists(Path.Combine(installed, "old.txt")));
            Assert.False(Directory.Exists(Path.Combine(PackagesDirectory, ".staging")));
        }

        [Fact]
        public async Task StageOfficialAsync_RequiresDriverListing_WhenReleaseIsDriver()
        {
            var token = TestContext.Current.CancellationToken;
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var zip = CreatePackage(driver: true);
            var (manifest, sums) = CreateReleaseMetadata(zip, ManifestJson(driver: true));
            var mismatch = await installer.StageOfficialAsync(Listing(), zip, manifest, sums, token);
            Assert.Equal("role-mismatch", mismatch.ErrorCode);
            var staged = await installer.StageOfficialAsync(Listing(driver: true), zip, manifest, sums, token);
            Assert.True(staged.IsSuccess, staged.ErrorMessage);
            Assert.True(installer.Commit(staged.StagedPackage!).IsSuccess);
        }

        [Fact]
        public async Task StageOfficialAsync_VerifiesReleaseSetBeforeStaging()
        {
            var archive = CreatePackage();
            var (manifest, checksums) = CreateReleaseMetadata(archive, ManifestJson());
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                Listing(), archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.NotNull(result.StagedPackage);
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsAmbiguousZipAssets()
        {
            var archive = CreatePackage();
            var (manifest, checksums) = CreateReleaseMetadata(archive, ManifestJson());
            var listing = Listing(
                [
                    new OfficialPluginAsset { Name = "plugin.zip", Url = "https://example.test/plugin.zip" },
                    new OfficialPluginAsset { Name = "other.zip", Url = "https://example.test/other.zip" }
                ]);
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                listing, archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("package-ambiguous", result.ErrorCode);
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsZipMissingFromChecksums()
        {
            var archive = CreatePackage();
            var (manifest, checksums) = CreateReleaseMetadata(
                archive, ManifestJson(), includePackage: false);
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                Listing(), archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("checksum-missing", result.ErrorCode);
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsManifestAssetHashMismatch()
        {
            var archive = CreatePackage();
            var (manifest, checksums) = CreateReleaseMetadata(
                archive, ManifestJson(), manifestHash: new string('0', 64));
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                Listing(), archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("checksum-mismatch", result.ErrorCode);
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsZipManifestVersionThatDiffersFromListing()
        {
            var archive = CreatePackage(version: "2.0.0");
            var (manifest, checksums) = CreateReleaseMetadata(archive, ManifestJson());
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                Listing(), archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("listing-mismatch", result.ErrorCode);
            Assert.False(Directory.Exists(PackagesDirectory));
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsZipManifestThatDiffersOnlyByResources()
        {
            var archive = CreatePackage(resources: ["process.read"]);
            var (manifest, checksums) = CreateReleaseMetadata(archive, ManifestJson());
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(
                Listing(), archive, manifest, checksums, TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("listing-mismatch", result.ErrorCode);
            Assert.False(Directory.Exists(PackagesDirectory));
        }

        [Theory]
        [InlineData("FocusRGB-Selection.json")]
        [InlineData("focusrgb-selection.json/bad")]
        [InlineData("../outside.txt")]
        [InlineData("/absolute.txt")]
        [InlineData("plugin.exe:payload")]
        [InlineData("CON")]
        [InlineData("NUL.txt")]
        [InlineData("folder/COM1.log")]
        [InlineData("folder/LPT9")]
        [InlineData("folder./file.txt")]
        [InlineData("folder/file.txt ")]
        public async Task StageAsync_RejectsUnsafePaths(string unsafePath)
        {
            var archive = CreatePackage(extraEntry: unsafePath);
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var inspected = await installer.InspectAsync(
                archive, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(inspected.IsSuccess);
            Assert.Equal("package-invalid", inspected.ErrorCode);
            Assert.False(File.Exists(Path.Combine(_temporaryDirectory.Path, "outside.txt")));
        }

        [Fact]
        public async Task StageAsync_RejectsSymbolicLinkEntry()
        {
            var archive = CreatePackage(symbolicLink: true);
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.InspectAsync(
                archive, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Contains("link or reparse point", result.ErrorMessage, StringComparison.Ordinal);
        }

        [Fact]
        public async Task InspectAsync_RejectsPackageOverFileCountLimit()
        {
            var archive = CreatePackage(additionalEntries: PluginPackageInstaller.MaximumEntryCount - 1);
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.InspectAsync(
                archive, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Contains("at most", result.ErrorMessage, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true, "Devices")]
        [InlineData(false, "Plugins")]
        public async Task InspectAsync_RejectsWrongRoleAndCollision_WhenUsingCustomZip(bool driver, string guidance)
        {
            var token = TestContext.Current.CancellationToken;
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var zip = CreatePackage(driver: driver);
            var mismatch = await installer.InspectAsync(zip, driver: !driver, cancellationToken: token);
            Assert.Equal("role-mismatch", mismatch.ErrorCode);
            Assert.Contains(guidance, mismatch.ErrorMessage);
            var staged = await installer.StageAsync(zip, "fake-output", Sha256(zip), driver, token);
            Assert.True(installer.Commit(staged.StagedPackage!).IsSuccess);
            var other = CreatePackage(driver: !driver);
            var conflict = await installer.StageAsync(other, "fake-output", Sha256(other), !driver, token);
            Assert.Equal("role-conflict", conflict.ErrorCode);
            using var inventory = new PluginInventory(PackagesDirectory);
            Assert.Equal(driver, Assert.Single(inventory.List([], [])).IsDriver);
        }

        [Fact]
        public void RemoveDriverData_ClearsOnlySelectedDirectory_WhenMultiplePackagesHaveSettings()
        {
            var data = Path.Combine(_temporaryDirectory.Path, "plugin-data");
            using var store = new PluginConfigurationStore(PackagesDirectory, data);
            Directory.CreateDirectory(Path.Combine(data, "lights", "nested"));
            Directory.CreateDirectory(Path.Combine(data, "lights-two"));
            store.RemoveDriverData("lights");
            Assert.False(Directory.Exists(Path.Combine(data, "lights")));
            Assert.True(Directory.Exists(Path.Combine(data, "lights-two")));
            Assert.Throws<ArgumentException>(() => store.RemoveDriverData(".."));
        }

        [Fact]
        public async Task StageAndCommit_IdentifiesDriverEvenAfterLaunchFailure_WhenCustomZipIsInstalled()
        {
            var archive = CreatePackage(resources: ["network.lan"], driver: true);
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var staged = await installer.StageAsync(archive, "fake-output", Sha256(archive), true, TestContext.Current.CancellationToken);
            Assert.True(staged.IsSuccess, staged.ErrorMessage);
            Assert.True(installer.Commit(staged.StagedPackage!).IsSuccess);
            using var inventory = new PluginInventory(PackagesDirectory);
            var installed = Assert.Single(inventory.List([], []));
            Assert.True(installed.IsDriver);
            Assert.False(installed.IsEnabled);
            Assert.Null(installed.Error);
            File.Delete(Path.Combine(PackagesDirectory, "fake-output", "plugin.exe"));
            var broken = Assert.Single(inventory.List(["fake-output"], []));
            Assert.True(broken.IsDriver);
            Assert.NotNull(broken.Error);
        }

        [Fact]
        public async Task StageAndCommit_ReplacesOnlyMatchingPackage()
        {
            var archive = CreatePackage();
            var installed = Path.Combine(PackagesDirectory, "fake-output");
            var other = Path.Combine(PackagesDirectory, "other-plugin");
            Directory.CreateDirectory(installed);
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(installed, "old.txt"), "old");
            File.WriteAllText(Path.Combine(other, "keep.txt"), "keep");
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var inspection = await installer.InspectAsync(
                archive, "fake-output", cancellationToken: TestContext.Current.CancellationToken);
            var staged = await installer.StageAsync(
                archive, "fake-output", inspection.Sha256!, cancellationToken: TestContext.Current.CancellationToken);

            var result = installer.Commit(staged.StagedPackage!);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(installed, "old.txt")));
            Assert.True(File.Exists(Path.Combine(installed, "plugin.exe")));
            Assert.True(File.Exists(Path.Combine(other, "keep.txt")));
        }

        [Fact]
        public void Uninstall_RemovesOnlyPackageAndPreservesSettings()
        {
            var installed = Path.Combine(PackagesDirectory, "fake-output");
            var other = Path.Combine(PackagesDirectory, "other-plugin");
            Directory.CreateDirectory(installed);
            Directory.CreateDirectory(other);
            var settings = Path.Combine(_temporaryDirectory.Path, "settings.json");
            File.WriteAllText(settings, "settings");
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = installer.Uninstall("fake-output");

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.False(Directory.Exists(installed));
            Assert.True(Directory.Exists(other));
            Assert.Equal("settings", File.ReadAllText(settings));
        }

        [Fact]
        public async Task Discard_RemovesUncommittedStagingDirectory()
        {
            var archive = CreatePackage();
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var inspected = await installer.InspectAsync(
                archive, cancellationToken: TestContext.Current.CancellationToken);
            var staged = await installer.StageAsync(
                archive, "fake-output", inspected.Sha256!, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(staged.IsSuccess, staged.ErrorMessage);

            installer.Discard(staged.StagedPackage!);

            Assert.False(Directory.Exists(staged.StagedPackage!.Directory));
        }

        public void Dispose()
        {
            _temporaryDirectory.Dispose();
        }

        [Fact]
        public async Task StageOfficialAsync_RejectsVerifiedManifestPermissionsThatDifferFromConsent()
        {
            var archive = CreatePackage(resources: ["filesystem.read"]);
            var (manifest, checksums) = CreateReleaseMetadata(archive, ManifestJson(resources: ["filesystem.read"]));
            var installer = new PluginPackageInstaller(PackagesDirectory);

            var result = await installer.StageOfficialAsync(Listing(), archive, manifest, checksums,
                TestContext.Current.CancellationToken);

            Assert.False(result.IsSuccess);
            Assert.Equal("listing-mismatch", result.ErrorCode);
            Assert.Contains("consent", result.ErrorMessage, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StageAsync_PreservesSelection_WhenLocalReinstallIsInvalidOrDiscarded()
        {
            var token = TestContext.Current.CancellationToken;
            var manifest = FakePluginPackage.Driver("plugin.exe", devices:
                [new() { Id = "one", DisplayName = "One", Files = ["one.bin"] },
                 new() { Id = "two", DisplayName = "Two" }]);
            var archive = CreatePackage(extraEntry: "one.bin", manifest: JsonSerializer.Serialize(manifest, PluginJson.Options));
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var first = await installer.StageAsync(archive, "fake-output", Sha256(archive), true, ["one"], token);
            Assert.True(first.IsSuccess, first.ErrorMessage);
            Assert.True(installer.Commit(first.StagedPackage!).IsSuccess);
            foreach (var selection in new string[]?[] { null, [], ["one", "one"], ["unknown"] })
            {
                var invalid = await installer.StageAsync(archive, "fake-output", Sha256(archive), true, selection, token);
                Assert.Equal("selection-invalid", invalid.ErrorCode);
            }
            var next = await installer.StageAsync(archive, "fake-output", Sha256(archive), true, ["two"], token);
            Assert.True(next.IsSuccess, next.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(next.StagedPackage!.Directory, "one.bin")));
            installer.Discard(next.StagedPackage);
            Assert.Equal(["one"], PluginPackage.Load(PackagesDirectory, "fake-output").Launch!.SelectedDeviceIds!);
            Assert.True(File.Exists(Path.Combine(PackagesDirectory, "fake-output", "one.bin")));
        }

        [Theory]
        [InlineData("plugin.exe")]
        [InlineData("missing")]
        [InlineData("../bad")]
        [InlineData("CON.txt")]
        [InlineData("focusrgb-plugin.json")]
        [InlineData("ONE.bin")]
        [InlineData("focusrgb-selection.json")]
        public async Task InspectAsync_RejectsPackage_WhenModelFileIsInvalid(string file)
        {
            var manifest = FakePluginPackage.Driver("plugin.exe", devices:
                [new() { Id = "one", DisplayName = "One", Files = ["one.bin"] },
                 new() { Id = "two", DisplayName = "Two", Files = [file] }]);
            var archive = CreatePackage(extraEntry: "one.bin", manifest: JsonSerializer.Serialize(manifest, PluginJson.Options));
            var installer = new PluginPackageInstaller(PackagesDirectory);
            var result = await installer.InspectAsync(archive, driver: true, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.IsSuccess);
            Assert.False(Directory.Exists(PackagesDirectory));
        }

        private string CreatePackage(
            string? extraEntry = null,
            bool symbolicLink = false,
            int additionalEntries = 0,
            string? manifest = null,
            string version = "1.0.0",
            IReadOnlyList<string>? resources = null, bool driver = false)
        {
            var path = Path.Combine(_temporaryDirectory.Path, $"package-{Guid.NewGuid():N}.zip");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            WriteEntry(archive, PluginPackage.ManifestFileName, manifest ?? ManifestJson(version, resources, driver));
            WriteEntry(archive, "plugin.exe", "plugin");
            if (extraEntry is not null) WriteEntry(archive, extraEntry, "unsafe");
            for (var index = 0; index < additionalEntries; index++)
                WriteEntry(archive, $"extra/{index}.txt", string.Empty);
            if (symbolicLink)
            {
                var link = archive.CreateEntry("link");
                link.ExternalAttributes = 0xA000 << 16;
                using var writer = new StreamWriter(link.Open());
                writer.Write("target");
            }
            return path;
        }

        private (string Manifest, string Checksums) CreateReleaseMetadata(
            string archive,
            string manifestJson,
            bool includePackage = true,
            string? manifestHash = null)
        {
            var manifest = Path.Combine(_temporaryDirectory.Path, $"manifest-{Guid.NewGuid():N}.json");
            var checksums = Path.Combine(_temporaryDirectory.Path, $"checksums-{Guid.NewGuid():N}.txt");
            File.WriteAllText(manifest, manifestJson);
            var lines = new List<string>();
            if (includePackage) lines.Add($"{Sha256(archive)}  plugin.zip");
            lines.Add($"{manifestHash ?? Sha256(manifest)}  {PluginPackage.ManifestFileName}");
            File.WriteAllLines(checksums, lines);
            return (manifest, checksums);
        }

        private static OfficialPluginListing Listing(
            IReadOnlyList<OfficialPluginAsset>? packageCandidates = null, bool driver = false) => new()
        {
            IsDriver = driver,
            Id = "fake-output",
            Name = "Fake Output",
            Version = "1.0.0",
            RepositoryUrl = "https://github.com/FocusRGB/FocusRGB-Plugin-Fake",
            ReleaseUrl = "https://github.com/FocusRGB/FocusRGB-Plugin-Fake/releases/tag/v1.0.0",
            PackageUrl = "https://example.test/plugin.zip",
            PackageFileName = "plugin.zip",
            PackageCandidates = packageCandidates ??
                [new OfficialPluginAsset { Name = "plugin.zip", Url = "https://example.test/plugin.zip" }],
            ManifestUrl = "https://example.test/focusrgb-plugin.json",
            ChecksumsUrl = "https://example.test/SHA256SUMS",
            ContractVersion = driver ? "1.5" : "1.0",
            Resources = [],
            OperatingSystems = OperatingSystems,
            Architectures = Architectures,
            IsCompatible = true
        };

        private static string ManifestJson(
            string version = "1.0.0",
            IReadOnlyList<string>? resources = null, bool driver = false) => JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "fake-output",
            version,
            contractVersion = driver ? "1.5" : "1.0",
            entryPoint = "plugin.exe",
            operatingSystems = OperatingSystems,
            architectures = Architectures,
            roles = driver ? ["driver"] : Roles,
            resources = resources ?? Array.Empty<string>(),
            license = "MIT"
        }, PluginJson.Options);

        private static string Sha256(string path) => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

        private static void WriteEntry(ZipArchive archive, string path, string content)
        {
            var entry = archive.CreateEntry(path);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }

        private static string CurrentOperatingSystem() => OperatingSystem.IsWindows()
            ? "windows"
            : OperatingSystem.IsMacOS() ? "macos" : "linux";
    }
}
