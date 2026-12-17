using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal static class ApplyRetention
{
    // The health process runs without input in a newly allocated Probe profile. Only files
    // written by the current-schema startup path are eligible; unknown probe bytes are retained.
    private static readonly string[] ProbeFiles =
    [
        "Probe/catalog.db", "Probe/downloader.db", "Probe/Database/organizer.db", "Probe/settings.json",
        "Probe/nexus-personal-api-key-removal.001.completed"
    ];
    private static readonly string[] ProbeDirectories =
    [
        "Probe", "Probe/Content", "Probe/Database", "Probe/Downloads", "Probe/legacy-moddownloader",
        "Probe/Library", "Probe/Logs", "Probe/Staging", "Probe/Temp", "Probe/WebView2"
    ];

    internal static async Task MaintainAsync(ApplyJournal current, ApplyJournal? active, byte[] key, CancellationToken token)
    {
        var candidates = new List<(ApplyJournal Transaction, ApplyIntent Intent, Version Version)>();
        foreach (var path in Directory.EnumerateDirectories(current.Control, "job-*").Take(5))
        {
            var id = Path.GetFileName(path)["job-".Length..];
            if (!Guid.TryParseExact(id, "N", out _))
                continue;
            try
            {
                var journal = ApplyJournal.ForJob(current.Program, id);
                if (journal.Job != active?.Job && UpdateRetention.HasPlan(journal.Folder))
                {
                    await UpdateRetention.ResumeAsync(journal.Folder, token).ConfigureAwait(false);
                    continue;
                }
                if (journal.ReadState().Phase != ApplyPhase.Committed)
                    continue;
                var intent = journal.Intent();
                var envelope = await journal.ReadEnvelopeAsync(intent, key, token).ConfigureAwait(false);
                var health = UpdateDisk.Read<HealthProof>(journal.ProbeReceipt);
                if (journal.HasExitProof(intent) && ValidHealth(journal, health) &&
                    envelope.Version == AppReleaseVersion.Parse(intent.NewVersion))
                    candidates.Add((journal, intent, envelope.Version));
            }
            catch (Exception ex) when (Preserve(ex)) { /* Unknown or interrupted jobs are not retirement candidates. */ }
        }

        var lastSuccessful = candidates.OrderByDescending(item => item.Version).FirstOrDefault().Transaction;
        foreach (var (journal, intent, _) in candidates)
        {
            if (journal.Job == active?.Job || journal.Job == lastSuccessful?.Job)
                continue;
            try { await RetireCommittedAsync(journal, intent, key, token).ConfigureAwait(false); }
            catch (Exception ex) when (Preserve(ex)) { /* A damaged retirement does not authorize removal. */ }
        }
    }

    private static async Task RetireCommittedAsync(ApplyJournal journal, ApplyIntent intent, byte[] key, CancellationToken token)
    {
        var previous = await InstalledUpdateInventory.ReadAsync(journal.Previous, key, token).ConfigureAwait(false);
        if (previous.Version != AppReleaseVersion.Parse(intent.OldVersion) ||
            previous.Files[InstalledUpdateInventory.Layout].Sha256 != intent.OldLayoutHash)
            throw new InvalidDataException("UpdateRetirementPrevious");

        var expected = previous.Files.Values.Select(file => file with { Path = "Previous/" + file.Path })
            .Concat(previous.Files.Values.Where(file => file.Path.StartsWith(InstalledUpdateInventory.HelperFolder, StringComparison.Ordinal)))
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        foreach (var file in new[] { "signed.json", "signature.bin", "request.json", "state.json", "closed.json", "health.json", "probe.lock" }
                     .Concat(ProbeFiles))
        {
            var path = UpdateRetention.Entry(journal.Folder, file);
            if (!file.StartsWith("Probe/", StringComparison.Ordinal) || File.Exists(path))
                expected.Add(file, await UpdateRetention.DescribeAsync(path, file, token).ConfigureAwait(false));
        }
        var directories = UpdateRetention.Ancestors(expected.Keys);
        directories.UnionWith(ProbeDirectories);
        await UpdateRetention.RetireAsync(journal.Folder, expected, directories, token).ConfigureAwait(false);
    }

    private static bool ValidHealth(ApplyJournal job, HealthProof proof) => proof.Job == job.Job &&
        proof.Ready && proof.Pid > 0 && Guid.TryParseExact(proof.Nonce, "N", out _);

    private static bool Preserve(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or JsonException or CryptographicException;
}
