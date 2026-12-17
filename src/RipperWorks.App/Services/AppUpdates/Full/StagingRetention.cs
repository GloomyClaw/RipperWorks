using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal static class StagingRetention
{
    internal static async Task<StagedAppUpdate?> MaintainAsync(string root, byte[] key, TimeProvider clock,
        Version installed, AppUpdateStager.HighWater? water, string requestedFingerprint, CancellationToken token)
    {
        StagedAppUpdate? prepared = null;
        foreach (var transaction in Directory.EnumerateDirectories(root, "release-*").Take(4))
        {
            if (!Guid.TryParseExact(Path.GetFileName(transaction)["release-".Length..], "N", out _))
                continue;
            try
            {
                if (UpdateRetention.HasPlan(transaction))
                {
                    await UpdateRetention.ResumeAsync(transaction, token).ConfigureAwait(false);
                    continue;
                }
                if (water is null || File.Exists(Path.Combine(transaction, "archive.part")))
                    continue;
                var json = Path.Combine(transaction, "signed.json");
                var sig = Path.Combine(transaction, "signature.bin");
                var payload = await UpdateDisk.ReadAsync(json, SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
                var signature = await UpdateDisk.ReadAsync(sig, 64, token).ConfigureAwait(false);
                var manifest = SignedUpdateManifest.Verify(payload, signature, key, installed: null, clock.GetUtcNow());
                var fingerprint = Convert.ToHexString(SHA256.HashData(payload));
                if (manifest.Sequence > water.Sequence || manifest.Sequence == water.Sequence && water.Fingerprint != fingerprint)
                    continue;
                var tree = Path.Combine(transaction, "tree");
                if (manifest.Version <= installed || manifest.Sequence < water.Sequence)
                {
                    var expected = manifest.Files.Values.Select(file => file with { Path = "tree/" + file.Path })
                        .ToDictionary(file => file.Path, StringComparer.Ordinal);
                    expected.Add("signed.json", new("signed.json", payload.Length, fingerprint));
                    expected.Add("signature.bin", new("signature.bin", signature.Length, Convert.ToHexString(SHA256.HashData(signature))));
                    await UpdateRetention.RetireAsync(transaction, expected, UpdateRetention.Ancestors(expected.Keys), token)
                        .ConfigureAwait(false);
                }
                else if (fingerprint == requestedFingerprint && manifest.Sequence == water.Sequence)
                {
                    await UpdateInventory.VerifyTreeAsync(tree, manifest.Files, token).ConfigureAwait(false);
                    prepared = new(transaction, tree, manifest);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                CryptographicException or JsonException or ArgumentException)
            {
                // Incomplete, damaged or ambiguous transactions are retained. The capacity gate
                // reports them separately from insufficient space.
            }
        }
        return prepared;
    }
}
