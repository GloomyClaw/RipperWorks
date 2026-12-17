#if RW_UPDATES_TEST_FIXTURE
using RipperWorks.App.Services.AppUpdates;

namespace RipperWorks.UpdateHost;

internal static class FaultCheckpoint
{
    internal static async Task ReachAsync(ApplyJournal journal, string checkpoint, int? probe, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("RW_SYNTHETIC_UPDATE_CHECKPOINT") != checkpoint)
            return;
        if (probe is not null)
            while (!File.Exists(Path.Combine(journal.ProbeRoot, "settings.json")))
                await Task.Delay(50, token).ConfigureAwait(false);
        UpdateDisk.Record(Path.Combine(journal.Folder, $"fault-{checkpoint}.json"), new
        {
            journal.Job, Phase = journal.ReadState().Phase.ToString(), Point = checkpoint,
            RunnerPid = Environment.ProcessId, ProbePid = probe,
            Live = Directory.Exists(journal.Program), Previous = Directory.Exists(journal.Previous),
            Next = Directory.Exists(journal.Next), Failed = Directory.Exists(journal.Failed),
            ReachedUtc = DateTimeOffset.UtcNow
        });
        await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
    }
}
#endif
