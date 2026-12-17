using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace RipperWorks.App.Services.OfficialLanguages;

internal sealed class OfficialLanguageCatalogService(
    string dataRoot, LanguagePackageStore store, Version? applicationVersion,
    HttpClient client, TimeProvider clock, byte[]? publicKey) : IDisposable
{
    internal const string PinResource = "RipperWorks.Languages.TrustedKey";
    private readonly string _directory = Path.GetFullPath(Path.Combine(dataRoot, "LanguageDistribution"));
    private readonly LanguageCatalogHttp _http = new(client, clock);
    internal Version? ApplicationVersion { get; } = applicationVersion;

    internal static byte[]? ReadEmbeddedPin()
    {
        var asm = typeof(OfficialLanguageCatalogService).Assembly;
        using var stream = asm.GetManifestResourceStream(PinResource);
        if (stream is null || stream.Length is <= 0 or > 1024) return null;
        var key = new byte[(int)stream.Length];
        stream.ReadExactly(key);
        try
        {
            using var languageKey = SignedLanguageCatalog.OpenKey(key);
            using var updaterPin = asm.GetManifestResourceStream("RipperWorks.Update.TrustedKey");
            if (updaterPin is not null && updaterPin.Length is > 0 and <= 1024)
            {
                var other = new byte[(int)updaterPin.Length];
                updaterPin.ReadExactly(other);
                using var updaterKey = SignedLanguageCatalog.OpenKey(other);
                if (languageKey.ExportSubjectPublicKeyInfo().SequenceEqual(updaterKey.ExportSubjectPublicKeyInfo()))
                    return null;
            }
            return key;
        }
        catch (CryptographicException) { return null; }
    }

    internal Task<SignedLanguageCatalog> RefreshAsync(CancellationToken token) => ExecuteAsync(
        async (ledger, key, bounded) => (await ReadAsync(ledger, key, bounded).ConfigureAwait(false)).Catalog, token);

    internal Task<LanguagePackage> InstallAsync(OfficialLanguageEntry selected, IReadOnlyList<LanguagePackage> current,
        LanguagePackage? consentedPrevious, IProgress<int>? progress, CancellationToken token) => ExecuteAsync(async (ledger, key, bounded) =>
    {
        var (commit, catalog) = await ReadAsync(ledger, key, bounded).ConfigureAwait(false);
        if (!catalog.Entries.Contains(selected) || !selected.IsCompatible(ApplicationVersion))
            throw new OfficialLanguageException(OfficialLanguageIssue.SelectionChanged);
        var path = LanguageCatalogLedger.Safe(Path.Combine(_directory, "incoming.json"));
        // The lifetime of this exact, exclusively created staging handle owns cleanup. No
        // arbitrary directory deletion or path reopen between verification and publication.
        await using var staged = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 16 * 1024,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await _http.ReadPackageAsync(commit, selected, staged, progress, bounded).ConfigureAwait(false);
        try
        {
            return await store.InstallVerifiedAsync(staged, selected, current, consentedPrevious, bounded).ConfigureAwait(false);
        }
        catch (LanguagePackageException ex) when (ex.Issue is LanguagePackageIssue.InvalidJson or LanguagePackageIssue.Incompatible or
            LanguagePackageIssue.InvalidMetadata or LanguagePackageIssue.UnsupportedFormat or LanguagePackageIssue.DuplicateKey or LanguagePackageIssue.BuiltIn)
        { throw new OfficialLanguageException(OfficialLanguageIssue.BadPackage); }
    }, token);

    private async Task<(string Commit, SignedLanguageCatalog Catalog)> ReadAsync(LanguageCatalogLedger ledger, byte[] key, CancellationToken token)
    {
        var commit = await _http.ResolveCommitAsync(token).ConfigureAwait(false);
        var data = await _http.ReadCatalogFileAsync(commit, signature: false, token).ConfigureAwait(false);
        var signature = await _http.ReadCatalogFileAsync(commit, signature: true, token).ConfigureAwait(false);
        var catalog = SignedLanguageCatalog.Verify(data, signature, key);
        await ledger.AcceptAsync(catalog, token).ConfigureAwait(false);
        return (commit, catalog);
    }

    private async Task<T> ExecuteAsync<T>(Func<LanguageCatalogLedger, byte[], CancellationToken, Task<T>> action, CancellationToken token)
    {
        if (publicKey is null) throw new OfficialLanguageException(OfficialLanguageIssue.KeyUnavailable);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var ledger = new LanguageCatalogLedger(_directory);
            using var slot = ledger.Lock();
            return await action(ledger, publicKey, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new OfficialLanguageException(OfficialLanguageIssue.Timeout); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new OfficialLanguageException(OfficialLanguageIssue.Storage); }
    }

    public void Dispose() => client.Dispose();
}
