using FocusRgb.App.Plugins.Runtime;
using FocusRgb.App.Plugins.Packages;
using FocusRgb.App.ViewModels;

namespace FocusRgb.App.Tests
{
    public sealed class OfficialPluginStateTests
    {
        [Theory]
        [InlineData("0.1.0", false)]
        [InlineData("0.0.9", true)]
        [InlineData("1.0.0", false)]
        public void OfficialList_HidesInstalledAndRestoresUninstalled(string installedVersion, bool hasUpdate)
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            viewModel.SetInstalledPlugins([new InstalledPluginInfo
                {
                    Id = "fake-output", DisplayName = "Fake", Version = installedVersion, IsOfficial = true
                }]);
            viewModel.Plugin.SetOfficialPlugins(OfficialPluginCatalogResult.Fresh(DateTimeOffset.UtcNow,
                [PluginPackageCacheTests.Listing()], "Ready"));
            Assert.Empty(viewModel.Plugin.OfficialPlugins);
            Assert.True(viewModel.Plugin.HasNoOfficialPlugins);
            Assert.Equal("All official plugins are installed.", viewModel.Plugin.OfficialPluginsEmptyMessage);
            Assert.Equal(hasUpdate, Assert.Single(viewModel.Plugin.InstalledPlugins).HasUpdate);
            viewModel.Plugin.RefreshPluginLists();
            Assert.Empty(viewModel.Plugin.OfficialPlugins);
            viewModel.SetInstalledPlugins([]);
            Assert.Equal("Install", Assert.Single(viewModel.Plugin.OfficialPlugins).ActionText);
            Assert.False(viewModel.Plugin.HasNoOfficialPlugins);
        }

        [Fact]
        public void EmptyList_PreservesDiscoveryFailureReason()
        {
            var viewModel = MainWindowViewModel.CreatePreview();
            viewModel.Plugin.SetOfficialPlugins(OfficialPluginCatalogResult.Unavailable("GitHub rate limit reached."));
            Assert.True(viewModel.Plugin.HasNoOfficialPlugins);
            Assert.Contains("rate limit", viewModel.Plugin.PluginsStatus, StringComparison.Ordinal);
            Assert.Equal(viewModel.Plugin.PluginsStatus, viewModel.Plugin.OfficialPluginsEmptyMessage);
        }
    }
}
