using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed record InstalledUpdateInventory(Version Version, string Contract, IReadOnlyDictionary<string, UpdateFile> Files)
{
    internal const string Layout = "app/update-layout.json";
    internal const string Signature = "app/update-layout.sig";
    internal const string HelperFolder = "app/UpdateHost/";
    internal const string Helper = HelperFolder + "RipperWorks.UpdateHost.exe";

    internal static async Task<InstalledUpdateInventory> ReadAsync(string root, byte[] key, CancellationToken token)
    {
        var layout = await UpdateDisk.ReadAsync(Path.Combine(root, Layout.Replace('/', '\\')),
            SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
        var signature = await UpdateDisk.ReadAsync(Path.Combine(root, Signature.Replace('/', '\\')), 64, token).ConfigureAwait(false);
        SignedUpdateManifest.VerifySignature(layout, signature, key);
        using var document = JsonDocument.Parse(layout, new JsonDocumentOptions { MaxDepth = 8 });
        var fields = SignedUpdateManifest.Fields(document.RootElement, "format", "repository", "dataContract", "version", "files");
        SignedUpdateManifest.Number(fields, "format", 1, 1);
        var contract = SignedUpdateManifest.String(fields, "dataContract");
        var version = AppReleaseVersion.Parse(SignedUpdateManifest.String(fields, "version"));
        if (version is null || contract != SignedUpdateManifest.DataContract ||
            SignedUpdateManifest.String(fields, "repository") != GitHubRelease.Repository)
            throw new InvalidDataException("UpdateInstalledLayoutIdentity");
        var files = new Dictionary<string, UpdateFile>(UpdateInventory.Parse(fields["files"]), StringComparer.Ordinal);
        if (!files.ContainsKey(Helper) || !files.TryAdd(Layout, Describe(Layout, layout)) ||
            !files.TryAdd(Signature, Describe(Signature, signature)))
            throw new InvalidDataException("UpdateInstalledLayoutFiles");
        await UpdateInventory.VerifyTreeAsync(root, files, token).ConfigureAwait(false);
        return new(version, contract, files);
    }

    internal bool Matches(InstalledUpdateInventory other) => Version == other.Version && Contract == other.Contract &&
        Files.Count == other.Files.Count && Files.All(item => other.Files.TryGetValue(item.Key, out var file) && file == item.Value);

    private static UpdateFile Describe(string path, byte[] bytes) =>
        new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
}
