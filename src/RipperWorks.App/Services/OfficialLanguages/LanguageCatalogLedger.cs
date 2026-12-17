using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RipperWorks.Core;

namespace RipperWorks.App.Services.OfficialLanguages;

internal sealed class LanguageCatalogLedger(string directory)
{
    private const int MaximumBytes = 128 * 1024;
    private const int MaximumCultures = 512;
    private static readonly JsonSerializerOptions Strict = new()
    {
        MaxDepth = 5, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    private sealed record Floor(string Version, string Digest);
    private sealed record State(int Format, long Sequence, string Digest, Dictionary<string, Floor> Packages);

    internal FileStream Lock()
    {
        Safe(directory);
        Directory.CreateDirectory(directory);
        var path = Safe(Path.Combine(directory, "catalog.lock"));
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new OfficialLanguageException(OfficialLanguageIssue.Busy); }
    }

    internal async Task AcceptAsync(SignedLanguageCatalog catalog, CancellationToken token)
    {
        var file = Safe(Path.Combine(directory, "verified-catalog.json"));
        var current = await LoadAsync(file, token).ConfigureAwait(false);
        if (catalog.Sequence < current.Sequence || catalog.Sequence == current.Sequence && catalog.Digest != current.Digest)
            throw new OfficialLanguageException(OfficialLanguageIssue.Replay);
        var packages = new Dictionary<string, Floor>(current.Packages, StringComparer.Ordinal);
        foreach (var entry in catalog.Entries)
        {
            if (packages.TryGetValue(entry.Id, out var floor) && (entry.Version < Version.Parse(floor.Version) ||
                    entry.Version == Version.Parse(floor.Version) && entry.Digest != floor.Digest))
                throw new OfficialLanguageException(OfficialLanguageIssue.Downgrade);
            packages[entry.Id] = new(entry.Version.ToString(3), entry.Digest);
        }
        if (catalog.Sequence == current.Sequence) return;
        if (packages.Count > MaximumCultures)
            throw new OfficialLanguageException(OfficialLanguageIssue.TooLarge);
        await PersistAsync(file, new(1, catalog.Sequence, catalog.Digest, packages), token).ConfigureAwait(false);
    }

    private static async Task<State> LoadAsync(string path, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > MaximumBytes)
                throw new OfficialLanguageException(OfficialLanguageIssue.Storage);
            var raw = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(raw, token).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<State>(raw, Strict);
            if (state is null || state.Format != 1 || state.Sequence < 1 || !SignedLanguageCatalog.IsDigest(state.Digest) ||
                state.Packages is null || state.Packages.Count > MaximumCultures || state.Packages.Any(item =>
                    SupportedLanguages.Normalize(item.Key) != item.Key || SupportedLanguages.IsBuiltIn(item.Key) ||
                    item.Value is null || !SignedLanguageCatalog.IsDigest(item.Value.Digest) ||
                    !Version.TryParse(item.Value.Version, out var v) || v.Build < 0 || v.Revision >= 0 || v.ToString(3) != item.Value.Version))
                throw new OfficialLanguageException(OfficialLanguageIssue.Storage);
            return state;
        }
        catch (FileNotFoundException) { return new(1, 0, "", new(StringComparer.Ordinal)); }
        catch (JsonException) { throw new OfficialLanguageException(OfficialLanguageIssue.Storage); }
    }

    private async Task PersistAsync(string destination, State state, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Strict);
        if (bytes.Length > MaximumBytes) throw new OfficialLanguageException(OfficialLanguageIssue.TooLarge);
        var pending = Safe(Path.Combine(directory, ".verified-catalog.tmp"));
        var owned = false;
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                owned = true;
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(Safe(pending), Safe(destination), overwrite: true);
            owned = false;
        }
        finally { if (owned) LanguagePackageStore.TryDeleteOwnedTemporary(pending); }
    }

    internal static string Safe(string path) { LanguagePackageStore.RequireSafeLocalPath(path); return path; }
}
