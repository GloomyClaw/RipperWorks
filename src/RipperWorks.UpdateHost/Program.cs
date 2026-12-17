using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RipperWorks.App.Services.AppUpdates;

namespace RipperWorks.UpdateHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is not [ "--apply" ] && args is not [ "--recover" ])
            return 2;
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidDataException("UpdateRunnerPath");
            var journal = ApplyJournal.FromRunner(exe);
            var key = SignedUpdateManifest.ReadPinnedKey(typeof(Program).Assembly) ?? throw new InvalidDataException("UpdateRunnerPin");
            var apply = new ProgramUpdate(journal, key);
            // Separate from the bounded parent wait; there are no indefinite disk or process waits.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var result = args[0] == "--apply"
                ? await apply.ApplyAsync(timeout.Token).ConfigureAwait(false)
                : await apply.RecoverAsync(timeout.Token).ConfigureAwait(false);
            Console.WriteLine($"RipperWorks update: {result}");
            if (result != ApplyPhase.Committed && !ApplyJournal.AllowsNormalStart(result))
                DescribeRecovery(journal);
            return result == ApplyPhase.Committed ? 0 : result == ApplyPhase.RolledBack ? 10 : 11;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or JsonException or CryptographicException or
            OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("RipperWorks update could not continue. No unknown files were removed.");
            Console.Error.WriteLine("If the original path is unavailable, run this saved UpdateHost with --recover after the application closes.");
            return 12;
        }
    }

    private static void DescribeRecovery(ApplyJournal journal) =>
        Console.WriteLine($"Keep both trees. To retry supported recovery, run \"{journal.Runner}\" --recover.");

    internal static Process StartApp(string executable, string? healthNonce = null)
    {
        var start = new ProcessStartInfo(UpdateLocalPath.Require(executable))
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        if (healthNonce is not null)
        {
            start.ArgumentList.Add("--rw-update-health");
            start.ArgumentList.Add(healthNonce);
        }
        return Process.Start(start) ?? throw new IOException("UpdateAppStart");
    }
}
