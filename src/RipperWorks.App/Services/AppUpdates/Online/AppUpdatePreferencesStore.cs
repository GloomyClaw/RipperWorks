using System.IO;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed record AppUpdatePreferences(bool AutoCheck = false, DateTimeOffset? LastSuccessUtc = null,
    string? RemindVersion = null, DateTimeOffset? RemindAfterUtc = null);

internal sealed class AppUpdatePreferencesStore(string directory)
{
    internal async Task<AppUpdatePreferences> ReadAsync(CancellationToken token)
    {
        try
        {
            var path = UpdateLocalPath.Require(Path.Combine(directory, "preferences.json"));
            if (!File.Exists(path))
                return new();
            await using var stream = File.OpenRead(path);
            if (stream.Length > 4096)
                return new();
            return await JsonSerializer.DeserializeAsync<AppUpdatePreferences>(stream, cancellationToken: token)
                .ConfigureAwait(false) ?? new();
        }
        catch (Exception ex) when (IsFileError(ex) || ex is JsonException)
        {
            return new();
        }
    }

    internal async Task SaveAsync(AppUpdatePreferences preferences, CancellationToken token)
    {
        UpdateLocalPath.Require(directory);
        Directory.CreateDirectory(directory);
        var path = UpdateLocalPath.Require(Path.Combine(directory, "preferences.json"));
        var temporary = UpdateLocalPath.Require(Path.Combine(directory, $"preferences-{Guid.NewGuid():N}.tmp"));
        var ownsTemporary = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                ownsTemporary = true;
                await JsonSerializer.SerializeAsync(stream, preferences, cancellationToken: token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            UpdateLocalPath.Require(path);
            UpdateLocalPath.Require(temporary);
            File.Move(temporary, path, overwrite: true);
            ownsTemporary = false;
        }
        finally
        {
            try { if (ownsTemporary) File.Delete(UpdateLocalPath.Require(temporary)); }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
    }

    internal static bool IsFileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
