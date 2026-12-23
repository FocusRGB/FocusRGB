using System.Security;
using System.Text;
using System.Text.Json;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Selection;

using static FocusRgb.Core.Persistence.LocalStateStore;

namespace FocusRgb.Core.Persistence
{
    internal sealed class StateFiles(string directory)
    {
        internal async Task<SaveResult> SerializeAndWriteAsync(
            string fileName,
            Func<string> serialize,
            CancellationToken cancellationToken)
        {
            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(directory);
                var content = serialize();
                tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
                await using (var stream = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                }))
                {
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                    await writer.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                await RetryPersistenceAsync(
                    () => File.Move(tempPath, PathFor(fileName), overwrite: true),
                    cancellationToken).ConfigureAwait(false);
                return SaveResult.Ok();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsPersistenceException(exception))
            {
                return SaveResult.Fail(Error(fileName, exception));
            }
            finally
            {
                if (tempPath is not null)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception exception) when (IsPersistenceException(exception))
                    {
                        // The target was never replaced; a later cleanup may remove this unique temp file.
                    }
                }
            }
        }

        internal RecoveryNotice ArchiveInvalid(
            string fileName,
            string kind,
            DateTimeOffset now,
            IReadOnlyList<ConfigurationError> errors)
        {
            var source = PathFor(fileName);
            var stamp = now.UtcDateTime.ToString("yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture);
            var archive = Path.Combine(directory, $"{fileName}.{kind}-{stamp}");
            for (var suffix = 1; File.Exists(archive); suffix++)
            {
                archive = Path.Combine(directory, $"{fileName}.{kind}-{stamp}-{suffix}");
            }
            File.Move(source, archive);
            return new RecoveryNotice
            {
                FileName = fileName,
                ArchivedPath = archive,
                Message = FormatErrors(errors)
            };
        }

        internal void BackupFile(string fileName, string kind, DateTimeOffset now)
        {
            var stamp = now.UtcDateTime.ToString("yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture);
            var backup = Path.Combine(directory, $"{fileName}.{kind}-{stamp}.backup");
            for (var suffix = 1; File.Exists(backup); suffix++)
                backup = Path.Combine(directory, $"{fileName}.{kind}-{stamp}-{suffix}.backup");
            File.Copy(PathFor(fileName), backup);
        }

        internal async Task<string> ReadAllTextAsync(string fileName, CancellationToken cancellationToken) =>
            await RetryPersistenceAsync(
                () => File.ReadAllTextAsync(PathFor(fileName), cancellationToken),
                cancellationToken).ConfigureAwait(false);

        private static async Task<T> RetryPersistenceAsync<T>(
            Func<Task<T>> action,
            CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (Exception exception) when (attempt < 4
                    && exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25 << attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static async Task RetryPersistenceAsync(Action action, CancellationToken cancellationToken) =>
            await RetryPersistenceAsync(() =>
            {
                action();
                return Task.FromResult(true);
            }, cancellationToken).ConfigureAwait(false);

        internal void CleanupTemporaryFiles()
        {
            foreach (var fileName in new[]
            {
                SettingsFileName, SettingsRecoveryFileName, StateFileName, NativeSetupFileName, GameCatalogFileName,
                GameCatalogRecoveryFileName, LayoutsFileName, LayoutsRecoveryFileName
            })
            {
                foreach (var path in Directory.EnumerateFiles(directory, $".{fileName}.*.tmp"))
                {
                    try
                    {
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(5)) continue;
                        File.Delete(path);
                    }
                    catch (Exception exception) when (IsPersistenceException(exception))
                    {
                    }
                }
            }
        }

        internal static PersistenceError Error(string fileName, Exception exception) => new()
        {
            FileName = fileName,
            Message = exception.Message
        };

        internal static bool IsPersistenceException(Exception exception) =>
            exception is IOException or UnauthorizedAccessException or SecurityException
                or NotSupportedException or InvalidOperationException;

        internal string PathFor(string fileName) => Path.Combine(directory, fileName);
    }
}
