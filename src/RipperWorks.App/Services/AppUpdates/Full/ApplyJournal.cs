using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace RipperWorks.App.Services.AppUpdates;

internal enum ApplyPhase
{
    Requested, Ready, ParkOldIntent, PublishNextIntent, HealthIntent,
    RemoveFailedIntent, RestoreOldIntent,
    Committed, RolledBack, Refused, ManualRecovery
}

internal sealed record ApplyIntent(string Job, string Program, int ParentPid, long ParentStarted,
    int SessionId, string OldVersion, string NewVersion, string EnvelopeHash, string OldLayoutHash,
    DateTimeOffset AuthorizedUntil);
internal sealed record ApplyState(ApplyPhase Phase, string? HealthNonce = null, int ProbePid = 0);
internal sealed record ExitProof(string Job, int Pid, long Started);
internal sealed record HealthProof(string Job, string Nonce, int Pid, bool Ready);

internal sealed class ApplyJournal
{
    private ApplyJournal(string program, string job)
    {
        if (!Guid.TryParseExact(job, "N", out _) || job != job.ToLowerInvariant())
            throw new InvalidDataException("UpdateJob");
        Program = UpdateDisk.CanonicalProgram(program);
        Control = UpdateDisk.ControlRoot(Program);
        Job = job;
        Folder = UpdateLocalPath.Require(Path.Combine(Control, "job-" + job));
    }

    internal string Program { get; }
    internal string Control { get; }
    internal string Job { get; }
    internal string Folder { get; }
    internal string Runner => Path.Combine(Folder, InstalledUpdateInventory.Helper.Replace('/', '\\'));
    internal string Next => Path.Combine(Folder, "Next");
    internal string Previous => Path.Combine(Folder, "Previous");
    internal string Failed => Path.Combine(Folder, "Failed");
    internal string Receipt => Path.Combine(Folder, "closed.json");
    internal string ProbeRoot => Path.Combine(Folder, "Probe");
    internal string ProbeReceipt => Path.Combine(Folder, "health.json");
    internal string SecretsFreeManifest => Path.Combine(Folder, "signed.json");
    internal string DetachedSignature => Path.Combine(Folder, "signature.bin");
    internal string BootLock => Path.Combine(Control, "boot.lock");
    internal string RunnerLock => Path.Combine(Control, "apply.lock");
    internal string Pointer => Path.Combine(Control, "active.json");
    internal string StatePath => Path.Combine(Folder, "state.json");
    internal string IntentPath => Path.Combine(Folder, "request.json");

    internal static ApplyJournal New(string program) => new(program, Guid.NewGuid().ToString("N"));
    internal static ApplyJournal ForJob(string program, string job) => new(program, job);

    internal static ApplyJournal? Active(string program)
    {
        var root = UpdateDisk.ControlRoot(program);
        var path = UpdateLocalPath.Require(Path.Combine(root, "active.json"));
        return File.Exists(path) ? new(program, UpdateDisk.Read<string>(path)) : null;
    }

    internal static ApplyJournal FromRunner(string exe)
    {
        var app = Path.GetDirectoryName(Path.GetDirectoryName(exe))!;
        var folder = UpdateLocalPath.Require(Path.GetDirectoryName(app)!);
        var intent = UpdateDisk.Read<ApplyIntent>(Path.Combine(folder, "request.json"));
        var journal = new ApplyJournal(intent.Program, intent.Job);
        if (!string.Equals(journal.Runner, exe, StringComparison.OrdinalIgnoreCase) || journal.Intent() != intent)
            throw new InvalidDataException("UpdateRunnerIdentity");
        return journal;
    }

    internal ApplyIntent Intent()
    {
        var value = UpdateDisk.Read<ApplyIntent>(IntentPath);
        if (value.Job != Job || !string.Equals(value.Program, Program, StringComparison.OrdinalIgnoreCase) ||
            value.ParentPid <= 0 || value.ParentStarted <= 0 || value.SessionId < 0 ||
            !Hash(value.EnvelopeHash) || !Hash(value.OldLayoutHash) ||
            AppReleaseVersion.Parse(value.OldVersion) is not { } oldVersion ||
            AppReleaseVersion.Parse(value.NewVersion) is not { } newVersion || newVersion <= oldVersion)
            throw new InvalidDataException("UpdateIntentIdentity");
        return value;
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    internal ApplyState ReadState()
    {
        var state = UpdateDisk.Read<ApplyState>(StatePath);
        if (!Enum.IsDefined(state.Phase) || (state.Phase == ApplyPhase.HealthIntent
                ? !Guid.TryParseExact(state.HealthNonce, "N", out _)
                : state.HealthNonce is not null))
            throw new InvalidDataException("UpdateJournalPhase");
        return state;
    }

    internal void Write(ApplyPhase phase, string? nonce = null, int probePid = 0) =>
        UpdateDisk.Record(StatePath, new ApplyState(phase, nonce, probePid), overwrite: true);

    internal bool OwnsPointer() => Active(Program)?.Job == Job;

    internal static void RequireLiveAuthorization(ApplyIntent intent)
    {
        var now = DateTimeOffset.UtcNow;
        if (intent.AuthorizedUntil <= now || intent.AuthorizedUntil > now.AddMinutes(4))
            throw new InvalidDataException("UpdateApplyAuthorizationExpired");
    }

    internal static bool AllowsNormalStart(ApplyPhase phase) => phase is
        ApplyPhase.Committed or ApplyPhase.RolledBack or ApplyPhase.Refused;

    internal bool HasExitProof(ApplyIntent intent) => File.Exists(Receipt) &&
        UpdateDisk.Read<ExitProof>(Receipt) == new ExitProof(Job, intent.ParentPid, intent.ParentStarted);

    internal static bool IsExactProcess(Process process, ApplyIntent intent) =>
        process.Id == intent.ParentPid && process.StartTime.ToUniversalTime().Ticks == intent.ParentStarted &&
        process.SessionId == intent.SessionId;

    internal async Task<SignedUpdateManifest> ReadEnvelopeAsync(ApplyIntent intent, byte[] key, CancellationToken token)
    {
        var bytes = await UpdateDisk.ReadAsync(SecretsFreeManifest, SignedUpdateManifest.MaximumBytes, token).ConfigureAwait(false);
        var signature = await UpdateDisk.ReadAsync(DetachedSignature, 64, token).ConfigureAwait(false);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != intent.EnvelopeHash)
            throw new InvalidDataException("UpdateEnvelopeMismatch");
        // Authorization against the fresh origin happens before handing the signed transaction to the
        // helper. Recovery only restores a proven previous tree; it does not need network access.
        return SignedUpdateManifest.Verify(bytes, signature, key, AppReleaseVersion.Parse(intent.OldVersion)!,
            DateTimeOffset.UtcNow);
    }
}
