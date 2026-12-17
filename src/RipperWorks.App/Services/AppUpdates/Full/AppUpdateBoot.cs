using System.Diagnostics;
using System.IO;
using System.Windows;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Infrastructure;

namespace RipperWorks.App.Services.AppUpdates;

internal static class AppUpdateBoot
{
    internal const string ProbeArgument = "--rw-update-health";

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("UpdateProcessPath");
            var program = Path.GetDirectoryName(exe)!;
            var wantsProbe = args.Length > 0 && args[0].Equals(ProbeArgument, StringComparison.Ordinal);
            if (!UpdateDisk.IsPortableHost(exe) && !wantsProbe && !Directory.Exists(UpdateDisk.ControlRoot(program)))
                return Run(null);

            var control = UpdateDisk.ControlRoot(program);
            if (wantsProbe)
            {
                var journal = ApplyJournal.Active(program) ?? throw new InvalidDataException("UpdateNotPending");
                using var probeLock = UpdateDisk.Lock(Path.Combine(journal.Folder, "probe.lock"),
                    FileAccess.ReadWrite, FileShare.None, FileMode.OpenOrCreate);
                var state = journal.ReadState();
                if (args.Length != 2 || state.Phase != ApplyPhase.HealthIntent || state.HealthNonce != args[1] ||
                    !Guid.TryParseExact(args[1], "N", out _) || Directory.Exists(journal.ProbeRoot))
                    return 17;
                var probeRoot = UpdateLocalPath.Require(journal.ProbeRoot);
                var instance = new SingleInstanceCoordinator("RipperWorks.UpdateProbe." + args[1]);
                return Run(new ProbeLaunch(journal, args[1], probeRoot, instance));
            }

            // In a directory the current user cannot maintain, a signed portable app can still
            // run manually. No apply system can establish a sibling workspace there.
            if (!Directory.Exists(control))
            {
                try { Directory.CreateDirectory(control); }
                catch (UnauthorizedAccessException) { return Run(null); }
            }
            var lockPath = Path.Combine(control, "boot.lock");
            if (!File.Exists(lockPath))
                using (UpdateDisk.Lock(lockPath, FileAccess.Write, FileShare.ReadWrite, FileMode.OpenOrCreate)) { }
            using var running = UpdateDisk.Lock(lockPath, FileAccess.Read, FileShare.Read);
            var active = ApplyJournal.Active(program);
            if (active is not null && !ApplyJournal.AllowsNormalStart(active.ReadState().Phase))
                return Refused(active);
            return Run(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            return Refused(null);
        }
    }

    private static int Run(ProbeLaunch? probe)
    {
        App app;
        if (probe is null)
            app = new App();
        else
        {
            var paths = new RipperWorksPaths(probe.Root, createDirectories: false);
            Environment.SetEnvironmentVariable("RIPPERWORKS_DATA_ROOT", probe.Root);
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", paths.WebView2Directory);
            // Fresh probe settings must not fall through to the product's default Downloads directory.
            Directory.CreateDirectory(Path.Combine(probe.Root, "legacy-moddownloader"));
            new AtomicJsonSettingsStore(paths).SaveAsync(new RipperWorksSettings
            {
                LibraryRoot = Path.Combine(probe.Root, "Library"),
                DownloaderTempRoot = paths.DownloaderDirectory
            }).GetAwaiter().GetResult();
            app = new App(paths, true, probe.Instance) { UpdateProbe = probe };
        }
        app.InitializeComponent();
        return app.Run();
    }

    private static int Refused(ApplyJournal? journal)
    {
        // Never open a UI or route OAuth/NXM arguments while the replacement owns the program tree.
        // The helper prints and records the recovery path; Shell activation must fail closed silently.
        _ = journal;
        return 17;
    }
}

internal sealed record ProbeLaunch(ApplyJournal Journal, string Nonce, string Root, SingleInstanceCoordinator Instance)
{
    internal void RecordReady(bool ready)
    {
        using var process = Process.GetCurrentProcess();
        UpdateDisk.Record(Journal.ProbeReceipt, new HealthProof(Journal.Job, Nonce, process.Id, ready), overwrite: true);
    }
}
