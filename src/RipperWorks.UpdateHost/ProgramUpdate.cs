using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RipperWorks.App.Services.AppUpdates;

namespace RipperWorks.UpdateHost;

internal sealed class ProgramUpdate(ApplyJournal journal, byte[] key)
{
    internal async Task<ApplyPhase> ApplyAsync(CancellationToken token)
    {
        ApplyPhase result;
        using (UpdateDisk.Lock(journal.RunnerLock, FileAccess.ReadWrite, FileShare.None))
        {
            var intent = ValidatePointer();
            if (journal.ReadState().Phase != ApplyPhase.Requested)
                throw new InvalidDataException("UpdateAlreadyStarted");
            try
            {
                ApplyJournal.RequireLiveAuthorization(intent);
                using var parent = Process.GetProcessById(intent.ParentPid);
                if (!ApplyJournal.IsExactProcess(parent, intent) || parent.MainModule?.FileName is not { } parentExe ||
                    !string.Equals(Path.GetFileName(parentExe), "RipperWorks.exe", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(UpdateDisk.CanonicalProgram(Path.GetDirectoryName(parentExe)!), journal.Program,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("UpdateWrongParent");
                var previous = await RequireOldAsync(journal.Program, intent, token).ConfigureAwait(false);
                await VerifyRunnerAsync(previous, token).ConfigureAwait(false);
                var envelope = await journal.ReadEnvelopeAsync(intent, key, token).ConfigureAwait(false);
                await RequireNextAsync(journal.Next, envelope, intent, token).ConfigureAwait(false);
                journal.Write(ApplyPhase.Ready);
                using var parentBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                parentBudget.CancelAfter(TimeSpan.FromSeconds(90));
                await parent.WaitForExitAsync(parentBudget.Token).ConfigureAwait(false);
                if (!journal.HasExitProof(intent))
                    throw new InvalidDataException("UpdateParentDidNotDrain");
            }
            catch (Exception ex) when (ExpectedFailure(ex))
            {
                journal.Write(ApplyPhase.Refused);
                return ApplyPhase.Refused;
            }
            using (UpdateDisk.Lock(journal.BootLock, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    ApplyJournal.RequireLiveAuthorization(intent);
                    await RequireOldAsync(journal.Program, intent, token).ConfigureAwait(false);
                    var envelope = await journal.ReadEnvelopeAsync(intent, key, token).ConfigureAwait(false);
                    await RequireNextAsync(journal.Next, envelope, intent, token).ConfigureAwait(false);
                    journal.Write(ApplyPhase.ParkOldIntent);
#if RW_UPDATES_TEST_FIXTURE
                    await FaultCheckpoint.ReachAsync(journal, "before-park", null, token).ConfigureAwait(false);
#endif
                    UpdateDisk.Move(journal.Program, journal.Previous);
#if RW_UPDATES_TEST_FIXTURE
                    await FaultCheckpoint.ReachAsync(journal, "after-park", null, token).ConfigureAwait(false);
#endif
                    journal.Write(ApplyPhase.PublishNextIntent);
                    UpdateDisk.Move(journal.Next, journal.Program);
#if RW_UPDATES_TEST_FIXTURE
                    await FaultCheckpoint.ReachAsync(journal, "after-publish", null, token).ConfigureAwait(false);
#endif
                    var nonce = Guid.NewGuid().ToString("N");
                    journal.Write(ApplyPhase.HealthIntent, nonce);
                    using var probe = Program.StartApp(Path.Combine(journal.Program, "RipperWorks.exe"), nonce);
#if RW_UPDATES_TEST_FIXTURE
                    await FaultCheckpoint.ReachAsync(journal, "during-health", probe.Id, token).ConfigureAwait(false);
#endif
                    using var healthBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    healthBudget.CancelAfter(TimeSpan.FromSeconds(35));
                    await probe.WaitForExitAsync(healthBudget.Token).ConfigureAwait(false);
                    var proof = UpdateDisk.Read<HealthProof>(journal.ProbeReceipt);
                    if (probe.ExitCode != 0 || proof != new HealthProof(journal.Job, nonce, probe.Id, true))
                        throw new InvalidDataException("UpdateHealthUnconfirmed");
#if RW_UPDATES_TEST_FIXTURE
                    await FaultCheckpoint.ReachAsync(journal, "before-commit", null, token).ConfigureAwait(false);
#endif
                    journal.Write(ApplyPhase.Committed);
                    result = ApplyPhase.Committed;
                }
                catch (Exception ex) when (ExpectedFailure(ex))
                {
                    result = await RecoverWhileLockedAsync(intent, token).ConfigureAwait(false);
                }
            }
        }

        if (result is ApplyPhase.Committed or ApplyPhase.RolledBack or ApplyPhase.Refused)
        {
            using var normal = Program.StartApp(Path.Combine(journal.Program, "RipperWorks.exe"));
        }
        return result;
    }

    internal async Task<ApplyPhase> RecoverAsync(CancellationToken token)
    {
        using var runner = UpdateDisk.Lock(journal.RunnerLock, FileAccess.ReadWrite, FileShare.None);
        var intent = ValidatePointer();
        using var boot = UpdateDisk.Lock(journal.BootLock, FileAccess.ReadWrite, FileShare.None);
        return await RecoverWhileLockedAsync(intent, token).ConfigureAwait(false);
    }

    private async Task<ApplyPhase> RecoverWhileLockedAsync(ApplyIntent intent, CancellationToken token)
    {
        var phase = journal.ReadState().Phase;
        if (ApplyJournal.AllowsNormalStart(phase))
            return phase; // A committed build could already have written user data.
        // A probe spawned before helper loss may still be alive, even if its PID never got recorded.
        // A late-starting probe will check the phase after taking the same non-shared file lease.
        using var probeLock = UpdateDisk.Lock(Path.Combine(journal.Folder, "probe.lock"),
            FileAccess.ReadWrite, FileShare.None, FileMode.OpenOrCreate);
        if (phase is ApplyPhase.Requested or ApplyPhase.Ready)
        {
            var original = await RequireOldAsync(journal.Program, intent, token).ConfigureAwait(false);
            await VerifyRunnerAsync(original, token).ConfigureAwait(false);
            journal.Write(ApplyPhase.Refused);
            return ApplyPhase.Refused;
        }

        if (!journal.HasExitProof(intent))
            return ApplyPhase.ManualRecovery;
        var envelope = await journal.ReadEnvelopeAsync(intent, key, token).ConfigureAwait(false);
        if (!Exists(journal.Previous))
        {
            // No rename occurred, or restore was interrupted just before the terminal journal record.
            var original = await RequireOldAsync(journal.Program, intent, token).ConfigureAwait(false);
            await VerifyRunnerAsync(original, token).ConfigureAwait(false);
            if (Exists(journal.Next))
                await RequireNextAsync(journal.Next, envelope, intent, token).ConfigureAwait(false);
            if (Exists(journal.Failed))
                await RequireNextAsync(journal.Failed, envelope, intent, token).ConfigureAwait(false);
            journal.Write(ApplyPhase.RolledBack);
            return ApplyPhase.RolledBack;
        }

        var backup = await RequireOldAsync(journal.Previous, intent, token).ConfigureAwait(false);
        await VerifyRunnerAsync(backup, token).ConfigureAwait(false);
        if (backup.Contract != SignedUpdateManifest.DataContract)
            return ApplyPhase.ManualRecovery;
        if (Exists(journal.Next))
            await RequireNextAsync(journal.Next, envelope, intent, token).ConfigureAwait(false);
        if (Exists(journal.Failed))
            await RequireNextAsync(journal.Failed, envelope, intent, token).ConfigureAwait(false);
        if (Exists(journal.Program))
        {
            if (Exists(journal.Next) || Exists(journal.Failed))
                return ApplyPhase.ManualRecovery;
            var newLayout = await RequireNextAsync(journal.Program, envelope, intent, token).ConfigureAwait(false);
            if (newLayout.Contract != backup.Contract)
                return ApplyPhase.ManualRecovery;
            journal.Write(ApplyPhase.RemoveFailedIntent);
            UpdateDisk.Move(journal.Program, journal.Failed);
        }
        journal.Write(ApplyPhase.RestoreOldIntent);
#if RW_UPDATES_TEST_FIXTURE
        await FaultCheckpoint.ReachAsync(journal, "before-restore", null, token).ConfigureAwait(false);
#endif
        UpdateDisk.Move(journal.Previous, journal.Program);
#if RW_UPDATES_TEST_FIXTURE
        await FaultCheckpoint.ReachAsync(journal, "after-restore", null, token).ConfigureAwait(false);
#endif
        journal.Write(ApplyPhase.RolledBack);
        return ApplyPhase.RolledBack;
    }

    private ApplyIntent ValidatePointer()
    {
        var intent = journal.Intent();
        using var current = Process.GetCurrentProcess();
        if (!journal.OwnsPointer() || current.SessionId != intent.SessionId)
            throw new InvalidDataException("UpdateSessionOrTransaction");
        return intent;
    }

    private async Task<InstalledUpdateInventory> RequireOldAsync(string folder, ApplyIntent intent, CancellationToken token)
    {
        var tree = await InstalledUpdateInventory.ReadAsync(folder, key, token).ConfigureAwait(false);
        if (tree.Version.ToString(3) != intent.OldVersion ||
            tree.Files[InstalledUpdateInventory.Layout].Sha256 != intent.OldLayoutHash)
            throw new InvalidDataException("UpdatePreviousVersionIdentity");
        return tree;
    }

    private async Task<InstalledUpdateInventory> RequireNextAsync(string folder, SignedUpdateManifest envelope,
        ApplyIntent intent, CancellationToken token)
    {
        var tree = await InstalledUpdateInventory.ReadAsync(folder, key, token).ConfigureAwait(false);
        if (tree.Version != envelope.Version || tree.Version.ToString(3) != intent.NewVersion ||
            tree.Files.Count != envelope.Files.Count ||
            envelope.Files.Any(item => !tree.Files.TryGetValue(item.Key, out var file) || file != item.Value))
            throw new InvalidDataException("UpdateNewVersionIdentity");
        return tree;
    }

    private Task VerifyRunnerAsync(InstalledUpdateInventory old, CancellationToken token)
    {
        var prefix = InstalledUpdateInventory.HelperFolder;
        var expected = old.Files.Values.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(file => file with { Path = file.Path[prefix.Length..] })
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        return UpdateInventory.VerifyTreeAsync(Path.GetDirectoryName(journal.Runner)!, expected, token);
    }

    private static bool Exists(string path) => Path.Exists(UpdateLocalPath.Require(path));

    private static bool ExpectedFailure(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or
        CryptographicException or JsonException or OperationCanceledException;
}
