using FocusRgb.Core.Configuration;
using FocusRgb.Core.Coordination;
using FocusRgb.Core.Persistence;
using FocusRgb.Core.Selection;

namespace FocusRgb.Core.Commands
{
    internal sealed class PreviewSession : IDisposable
    {
        private readonly CancellationTokenSource _lifetime;
        internal ProfilePreview Preview { get; }
        internal CancellationToken Token => _lifetime.Token;

        internal PreviewSession(string profileId, int durationSeconds, string source, CancellationToken cancellationToken)
        {
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _lifetime.CancelAfter(TimeSpan.FromSeconds(durationSeconds));
            Preview = new ProfilePreview(Guid.NewGuid().ToString("N"), profileId,
                DateTimeOffset.UtcNow.AddSeconds(durationSeconds), source);
        }

        internal Task ApplyAsync(OutputCoordinator output, SettingsDocument settings, SelectionStateDocument state)
        {
            var temporary = new SelectionStateDocument
            {
                SchemaVersion = state.SchemaVersion, Mode = "manual",
                ManualProfile = Preview.ProfileId, LastSelectedProfile = Preview.ProfileId, UpdatedAt = state.UpdatedAt
            };
            return output.ApplyAsync(settings, temporary,
                new SelectionReason { Kind = "preview" }, cancellationToken: Token);
        }

        internal void Cancel() => _lifetime.Cancel();
        public void Dispose() => _lifetime.Dispose();
    }
}
