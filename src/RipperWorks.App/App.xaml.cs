using System.Windows;
using System.Windows.Threading;
using RipperWorks.App.Services;
using RipperWorks.Core;
using RipperWorks.Infrastructure;
#if RW_UPDATES_FULL
using System.IO;
using RipperWorks.App.Services.AppUpdates;
#endif

namespace RipperWorks.App;

public partial class App : Application
{
    private readonly StartupExceptionLogger _exceptionLogger;
    private readonly ApplicationRuntime _runtime;
    private readonly bool _startRuntimeOnStartup;
    private static readonly TimeSpan ShellShutdownTimeout =
        TimeSpan.FromSeconds(8);
#if RW_UPDATES_FULL
    internal ProbeLaunch? UpdateProbe { get; init; }
    private IDisposable? _updateFreeze;
    private ApplyJournal? _shutdownProof;
    private bool _probeReady;
#endif

    public App()
        : this(new RipperWorksPaths(dataRoot: null, createDirectories: false), startRuntimeOnStartup: true)
    {
    }

    internal App(RipperWorksPaths paths, bool startRuntimeOnStartup,
        ISingleInstanceCoordinator? singleInstance = null)
    {
        _startRuntimeOnStartup = startRuntimeOnStartup;
        _exceptionLogger = new StartupExceptionLogger(paths);
        _runtime = ApplicationComposition.Build(paths, _exceptionLogger, singleInstance);
        _runtime.ActivationRequested += Runtime_OnActivationRequested;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal ApplicationRuntimeState RuntimeState => _runtime.State;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!_startRuntimeOnStartup)
            return;
        var argument = e.Args.FirstOrDefault(value =>
            value.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("ripperworks:", StringComparison.OrdinalIgnoreCase));
        try
        {
            if (!await _runtime.StartAsync(argument))
            {
                Shutdown();
                return;
            }
        }
        catch (InstanceActivationRejectedException)
        {
            ShowActivationMessage(argument?.StartsWith("ripperworks:", StringComparison.OrdinalIgnoreCase) == true
                ? "NexusOAuthDeliveryFailed" : "NxmActivationDeliveryFailed");
            Shutdown(1);
            return;
        }
        var window = new MainWindow
        {
            DataContext = _runtime.MainViewModel
        };
        MainWindow = window;
#if RW_UPDATES_FULL
        if (UpdateProbe is null)
            _runtime.MainViewModel.Settings.AppUpdates?.AttachApply(ApplyUpdateAsync);
        else
        {
            window.IsEnabled = false;
            window.ContentRendered += ProbeContentRendered;
        }
#endif
        window.Show();
        if (argument is not null)
            await RouteActivationAsync(new InstanceMessage(argument, false));
    }

    private void Runtime_OnActivationRequested(
        object? sender,
        InstanceMessage message)
    {
#if RW_UPDATES_FULL
        var admission = _runtime.UpdateAdmission?.TryAcquire();
        if (_runtime.UpdateAdmission is not null && admission is null)
            throw new InstanceActivationRejectedException();
#endif
        var operation = Dispatcher.InvokeAsync(
            async () =>
        {
#if RW_UPDATES_FULL
            using var activation = admission;
#endif
            if (MainWindow is { } window)
            {
                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.Activate();
                window.Topmost = true;
                window.Topmost = false;
                window.Focus();
            }
            await RouteActivationAsync(message);
        });
#if RW_UPDATES_FULL
        _ = ObserveActivationAsync(operation.Task.Unwrap(), admission);
#else
        _ = ObserveActivationAsync(operation.Task.Unwrap());
#endif
    }

    private async Task RouteActivationAsync(InstanceMessage message)
    {
        if (message.Kind == InstanceActivationKind.NexusDownload)
        {
            await _runtime.HandleExternalArgumentAsync(message.Argument);
        }
        else if (message.Kind == InstanceActivationKind.NexusOAuth)
        {
            try
            {
                var result = await _runtime.HandleOAuthCallbackAsync(message.Argument);
                if (result is NexusSignInIssue.NoActiveAttempt or NexusSignInIssue.InvalidCallback or
                    NexusSignInIssue.StateMismatch or NexusSignInIssue.AttemptExpired)
                    ShowActivationMessage("NexusOAuthCallbackRejected");
            }
            catch (Exception)
            {
                ShowActivationMessage("NexusOAuthCallbackRejected");
            }
        }
    }

    private void ShowActivationMessage(string key) =>
        MessageBox.Show(_runtime.ActivationMessage(key), "RipperWorks", MessageBoxButton.OK, MessageBoxImage.Information);

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            var shutdown = _runtime.DisposeAsync().AsTask();
            WpfShutdownBridge.Wait(
                Dispatcher,
                shutdown,
                ShellShutdownTimeout);
#if RW_UPDATES_FULL
            if (_runtime.State == ApplicationRuntimeState.Disposed)
            {
                if (_shutdownProof is { } journal && _updateFreeze is not null && e.ApplicationExitCode == 0 &&
                    journal.OwnsPointer() && journal.ReadState().Phase == ApplyPhase.Ready)
                {
                    var intent = journal.Intent();
                    UpdateDisk.Record(journal.Receipt, new ExitProof(journal.Job, intent.ParentPid, intent.ParentStarted));
                }
                if (UpdateProbe is { } probe && _probeReady && e.ApplicationExitCode == 0)
                    probe.RecordReady(true);
            }
#endif
        }
        catch (TimeoutException exception)
        {
            _exceptionLogger.Log("ApplicationShutdownTimeout", exception);
        }
        catch (Exception exception)
        {
            _exceptionLogger.Log("ApplicationShutdown", exception);
        }
        finally
        {
            _runtime.ActivationRequested -= Runtime_OnActivationRequested;
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -=
                OnCurrentDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -=
                OnUnobservedTaskException;
            base.OnExit(e);
        }
    }

    private async Task ObserveActivationAsync(Task activation, IDisposable? lease = null)
    {
        try
        {
            await activation;
        }
        catch (Exception exception)
        {
            _exceptionLogger.Log("ApplicationActivation", exception);
        }
        finally { lease?.Dispose(); }
    }

#if RW_UPDATES_FULL
    private async Task<string> ApplyUpdateAsync(StagedAppUpdate stage, GitHubRelease release,
        string dataRoot, CancellationToken cancellationToken)
    {
        var gate = _runtime.UpdateAdmission?.TryFreeze();
        if (gate is null)
            return "AppUpdatesBusy";
        if (!_runtime.TryReserveOAuthForUpdate())
        {
            gate.Dispose();
            return "AppUpdatesBusy";
        }
        _updateFreeze = gate;
        var committedToExit = false;
        var window = MainWindow;
        if (window is not null)
            window.IsEnabled = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("UpdateProcessPath");
            var journal = await Task.Run(async () =>
            {
                var prepared = await new UpdateApplyLauncher(exe, dataRoot).PrepareAsync(stage, release, deadline.Token).ConfigureAwait(false);
                await UpdateApplyLauncher.StartAndWaitReadyAsync(prepared, deadline.Token).ConfigureAwait(false);
                return prepared;
            }, deadline.Token);
            _shutdownProof = journal;
            committedToExit = true;
            _ = Dispatcher.BeginInvoke(() => Shutdown(), DispatcherPriority.Background);
            return "AppUpdatesRestarting";
        }
        catch (UpdateSpaceException) { return "AppUpdatesNoSpace"; }
        catch (UpdateTransactionLimitException) { return "AppUpdatesTransactionLimit"; }
        catch (UpdateRecoveryPendingException) { return "AppUpdatesRecoveryPending"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or OperationCanceledException or
            System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            return "AppUpdatesApplyRefused";
        }
        finally
        {
            if (!committedToExit)
            {
                _runtime.ReleaseOAuthForUpdate();
                _updateFreeze = null;
                gate.Dispose();
                if (window is not null)
                    window.IsEnabled = true;
            }
        }
    }

    private void ProbeContentRendered(object? sender, EventArgs e)
    {
        var window = (MainWindow)sender!;
        window.ContentRendered -= ProbeContentRendered;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _probeReady = ReferenceEquals(window, MainWindow) && window.IsLoaded && window.IsVisible &&
                _runtime.State == ApplicationRuntimeState.Started;
            Shutdown(_probeReady ? 0 : 1);
        };
        timer.Start();
    }
#endif

    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        LibrarySelectionDiagnostics.Dump(
            nameof(Application.DispatcherUnhandledException),
            e.Exception);
        var logPath = _exceptionLogger.Log(
            nameof(Application.DispatcherUnhandledException),
            e.Exception);
        e.Handled = true;
        MessageBox.Show(
            $"RipperWorks could not start.{Environment.NewLine}" +
            $"Full error details: {logPath}",
            "RipperWorks",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(1);
    }

    private void OnCurrentDomainUnhandledException(
        object sender,
        UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception
            ?? new InvalidOperationException(
                $"Unhandled non-Exception object: {e.ExceptionObject}");
        LibrarySelectionDiagnostics.Dump(
            nameof(AppDomain.UnhandledException),
            exception);
        _exceptionLogger.Log(
            nameof(AppDomain.UnhandledException),
            exception);
    }

    private void OnUnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e)
    {
        LibrarySelectionDiagnostics.Dump(
            nameof(TaskScheduler.UnobservedTaskException),
            e.Exception);
        _exceptionLogger.Log(
            nameof(TaskScheduler.UnobservedTaskException),
            e.Exception);
        e.SetObserved();
    }
}
