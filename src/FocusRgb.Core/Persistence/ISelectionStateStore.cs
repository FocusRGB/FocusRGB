using FocusRgb.Core.Configuration;

namespace FocusRgb.Core.Persistence
{
    /// <summary>Persists the application documents owned by the shared command service.</summary>
    public interface IApplicationStateStore : ISelectionStateStore
    {
        Task<SaveResult> SaveNativeSetupAsync(NativeSetupDocument nativeSetup, CancellationToken cancellationToken = default) =>
            Task.FromResult(SaveResult.Fail(new PersistenceError
            {
                FileName = LocalStateStore.NativeSetupFileName, Message = "Native setup storage unavailable."
            }));

        Task<SaveResult> SaveLayoutsAsync(NativeLayoutsDocument layouts, CancellationToken cancellationToken = default) =>
            Task.FromResult(SaveResult.Fail(new PersistenceError
            {
                FileName = LocalStateStore.LayoutsFileName, Message = "Layout storage unavailable."
            }));

        Task<SaveResult> SavePreviewJournalAsync(string? profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(SaveResult.Fail(new PersistenceError
            {
                FileName = "preview.json", Message = "This state store does not support safe output previews."
            }));

        /// <summary>Atomically saves validated application settings.</summary>
        Task<SaveResult> SaveSettingsAsync(
            SettingsDocument settings,
            CancellationToken cancellationToken = default);

        /// <summary>Atomically saves the validated app-owned game catalog.</summary>
        Task<SaveResult> SaveGameCatalogAsync(
            GameCatalogDocument catalog,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Persists validated selection intent for shared UI and future MCP commands.</summary>
    public interface ISelectionStateStore
    {
        /// <summary>Atomically saves selection intent after validating its profile references.</summary>
        Task<SaveResult> SaveStateAsync(
            SelectionStateDocument state,
            SettingsDocument settings,
            CancellationToken cancellationToken = default);
    }
}
