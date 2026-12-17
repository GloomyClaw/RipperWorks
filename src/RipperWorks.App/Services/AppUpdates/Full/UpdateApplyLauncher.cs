using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed class UpdateApplyLauncher(string executable, string dataRoot)
{
    internal async Task<ApplyJournal> PrepareAsync(StagedAppUpdate stage, GitHubRelease release, CancellationToken token)
    {
        var program = UpdateDisk.CanonicalProgram(Path.GetDirectoryName(UpdateLocalPath.Require(executable))!);
        if (!UpdateDisk.IsPortableHost(executable) || UpdateLocalPath.Overlaps(program, dataRoot))
            throw new InvalidDataException("UpdateUnsupportedInstallation");
        var staging = Path.Combine(dataRoot, "AppUpdates", "Staging");
        if (!string.Equals(Path.GetDirectoryName(stage.Transaction), staging, StringComparison.OrdinalIgnoreCase) ||
            stage.Tree != Path.Combine(stage.Transaction, "tree"))
            throw new InvalidDataException("UpdateStagingLocation");
        using var stageLock = UpdateDisk.Lock(Path.Combine(staging, "staging.lock"),
            FileAccess.ReadWrite, FileShare.None, FileMode.OpenOrCreate);
        var authorizedUntil = DateTimeOffset.UtcNow.AddMinutes(4);
        var key = SignedUpdateManifest.ReadPinnedKey(typeof(UpdateApplyLauncher).Assembly) ??
            throw new InvalidDataException("UpdatePin");
        var old = await InstalledUpdateInventory.ReadAsync(program, key, token).ConfigureAwait(false);
        if (old.Version != AppReleaseVersion.Parse(AppReleaseVersion.InstalledText))
            throw new InvalidDataException("UpdateOldVersion");
        var payload = await UpdateDisk.ReadAsync(Path.Combine(stage.Transaction, "signed.json"),
            SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
        var signature = await UpdateDisk.ReadAsync(Path.Combine(stage.Transaction, "signature.bin"), 64, token).ConfigureAwait(false);
        var envelope = SignedUpdateManifest.Verify(payload, signature, key, old.Version, DateTimeOffset.UtcNow);
        envelope.RequireSelection(release, payload, signature, DateTimeOffset.UtcNow);
        var water = UpdateDisk.Read<AppUpdateStager.HighWater>(Path.Combine(staging, "verified-release.json"));
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        if (stage.Manifest.Sequence != envelope.Sequence || stage.Manifest.Version != envelope.Version ||
            water.Sequence != envelope.Sequence || water.Fingerprint != digest)
            throw new InvalidDataException("UpdateStagingSuperseded");
        await UpdateInventory.VerifyTreeAsync(stage.Tree, envelope.Files, token).ConfigureAwait(false);
        var newLayout = await InstalledUpdateInventory.ReadAsync(stage.Tree, key, token).ConfigureAwait(false);
        if (newLayout.Version != envelope.Version || old.Contract != newLayout.Contract)
            throw new InvalidDataException("UpdateDataCompatibility");

        var journal = ApplyJournal.New(program);
        Directory.CreateDirectory(journal.Control);
        using var preparation = UpdateDisk.Lock(journal.RunnerLock, FileAccess.ReadWrite, FileShare.None, FileMode.OpenOrCreate);
        var active = RequireQuiescentJournal(program);
        await ApplyRetention.MaintainAsync(journal, active, key, token).ConfigureAwait(false);
        if (Directory.EnumerateDirectories(journal.Control, "job-*").Take(4).Count() >= 4)
            throw new UpdateTransactionLimitException();
        var runner = old.Files.Values.Where(file => file.Path.StartsWith(InstalledUpdateInventory.HelperFolder,
            StringComparison.Ordinal)).ToArray();
        if (runner.Any(item => Path.Combine(journal.Folder, item.Path).Length >= 260))
            throw new InvalidDataException("UpdateHelperPathTooLong");
        var required = runner.Sum(item => item.Size) + envelope.Files.Values.Sum(item => item.Size) + 128L * 1024 * 1024;
        if (new DriveInfo(Path.GetPathRoot(program)!).AvailableFreeSpace < required)
            throw new UpdateSpaceException();
        Directory.CreateDirectory(journal.Folder);
        await UpdateDisk.CopyVerifiedAsync(program, journal.Folder, runner, token).ConfigureAwait(false);
        await UpdateDisk.CopyVerifiedAsync(stage.Tree, journal.Next, envelope.Files.Values, token).ConfigureAwait(false);
        await WriteArtifactAsync(journal.SecretsFreeManifest, payload, token).ConfigureAwait(false);
        await WriteArtifactAsync(journal.DetachedSignature, signature, token).ConfigureAwait(false);
        using var current = Process.GetCurrentProcess();
        UpdateDisk.Record(journal.IntentPath, new ApplyIntent(journal.Job, program, current.Id,
            current.StartTime.ToUniversalTime().Ticks, current.SessionId, old.Version.ToString(3), envelope.Version.ToString(3), digest,
            old.Files[InstalledUpdateInventory.Layout].Sha256, authorizedUntil));
        journal.Write(ApplyPhase.Requested);
        return journal;
    }

    internal static async Task StartAndWaitReadyAsync(ApplyJournal journal, CancellationToken token)
    {
        using (UpdateDisk.Lock(journal.RunnerLock, FileAccess.ReadWrite, FileShare.None))
        {
            RequireQuiescentJournal(journal.Program);
            UpdateDisk.Record(journal.Pointer, journal.Job, overwrite: true);
        }
        var start = ProcessStart(journal.Runner);
        start.ArgumentList.Add("--apply");
        Process? launched = null;
        try { launched = Process.Start(start) ?? throw new IOException("UpdateHelperStart"); }
        finally { if (launched is null) RefuseUnstarted(journal); }
        using var runner = launched;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        while (!runner.HasExited && !deadline.IsCancellationRequested)
        {
            var state = journal.ReadState();
            if (state.Phase == ApplyPhase.Ready)
                return;
            if (state.Phase != ApplyPhase.Requested)
                break;
            await Task.Delay(150, deadline.Token).ConfigureAwait(false);
        }
        if (runner.HasExited)
            RefuseUnstarted(journal);
        throw new IOException("UpdateHelperNotReady");
    }

    private static void RefuseUnstarted(ApplyJournal journal)
    {
        using var gate = UpdateDisk.Lock(journal.RunnerLock, FileAccess.ReadWrite, FileShare.None);
        if (journal.OwnsPointer() && journal.ReadState().Phase == ApplyPhase.Requested)
            journal.Write(ApplyPhase.Refused);
    }

    private static ApplyJournal? RequireQuiescentJournal(string program)
    {
        try
        {
            var active = ApplyJournal.Active(program);
            if (active is not null && !ApplyJournal.AllowsNormalStart(active.ReadState().Phase))
                throw new UpdateRecoveryPendingException();
            return active;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            throw new UpdateRecoveryPendingException();
        }
    }

    internal static ProcessStartInfo ProcessStart(string exe) => new(UpdateLocalPath.Require(exe))
    {
        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)!
    };

    private static async Task WriteArtifactAsync(string path, byte[] payload, CancellationToken token)
    {
        await using var file = new FileStream(UpdateLocalPath.Require(path), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await file.WriteAsync(payload, token).ConfigureAwait(false);
        file.Flush(flushToDisk: true);
    }
}
