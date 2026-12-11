using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using RipperWorks.Core;

namespace RipperWorks.Infrastructure;

public sealed class SingleInstanceCoordinator : ISingleInstanceCoordinator
{
    private static readonly TimeSpan FrameBudget = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding Encoding = new(false, true);
    private readonly object _gate = new();
    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private CancellationTokenSource? _listenerCancellation;
    private Task? _listener;
    private Task? _stop;

    public SingleInstanceCoordinator(string instanceName = "RipperWorks.SingleInstance.v1")
    {
        _mutexName = @"Local\" + instanceName;
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var sid = identity.User ?? throw new InvalidOperationException("Windows user identity is not available.");
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.GetBytes($"{sid.Value}:{process.SessionId}")));
        _pipeName = $"{instanceName}.activation.{scope}";
    }

    public event EventHandler<InstanceMessage>? MessageReceived;
    internal string PipeName => _pipeName;

    public async Task<bool> StartAsync(string? argument, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_mutex is not null || _stop is not null)
                throw new InvalidOperationException("The single-instance listener was already used.");
            var mutex = new Mutex(false, _mutexName, out var primary);
            if (primary)
            {
                NamedPipeServerStream server;
                try { server = CreateServer(); }
                catch { mutex.Dispose(); throw; }
                _mutex = mutex;
                var lifetime = _listenerCancellation = new CancellationTokenSource();
                _listener = ListenAsync(server, lifetime.Token);
                return true;
            }
            mutex.Dispose();
        }

        var value = string.IsNullOrWhiteSpace(argument) ? new InstanceMessage("", true) : new(argument, false);
        await SendAsync(value, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private NamedPipeServerStream CreateServer() => new(_pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly |
        PipeOptions.FirstPipeInstance);

    private async Task ListenAsync(NamedPipeServerStream first, CancellationToken token)
    {
        NamedPipeServerStream? next = first;
        while (!token.IsCancellationRequested)
        {
            using var server = next ?? CreateServer();
            next = null;
            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                await ReceiveAsync(server, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { /* Bound each peer, not the listener. */ }
            catch (IOException) { /* EOF or a broken pipe never reuses that Windows handle. */ }
        }
        next?.Dispose();
    }

    private async Task ReceiveAsync(NamedPipeServerStream server, CancellationToken token)
    {
        if (!InstancePipePeer.IsTrusted(server.SafePipeHandle, receiver: true))
            return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(FrameBudget);
        var header = new byte[5];
        await server.ReadExactlyAsync(header, budget.Token).ConfigureAwait(false);
        var kind = (InstanceActivationKind)header[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > NexusOAuthProtocol.MaxCallbackLength)
            return;
        var payload = new byte[length];
        var accepted = false;
        try
        {
            await server.ReadExactlyAsync(payload, budget.Token).ConfigureAwait(false);
            var message = new InstanceMessage(Encoding.GetString(payload), kind == InstanceActivationKind.Activate);
            if (message.Kind == kind && ValidMessage(message) && MessageReceived is { } receive)
            {
                receive(this, message);
                accepted = true;
            }
        }
        catch (DecoderFallbackException) { }
        catch (InstanceActivationRejectedException) { }
        finally { CryptographicOperations.ZeroMemory(payload); }
        header[0] = accepted ? (byte)1 : (byte)0;
        await server.WriteAsync(header.AsMemory(0, 1), budget.Token).ConfigureAwait(false);
    }

    private async Task SendAsync(InstanceMessage message, CancellationToken caller)
    {
        if (!ValidMessage(message))
            throw new InstanceActivationRejectedException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        var frame = new byte[5 + Encoding.GetByteCount(message.Argument)];
        try
        {
            frame[0] = (byte)message.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), frame.Length - 5);
            Encoding.GetBytes(message.Argument, frame.AsSpan(5));
            await client.ConnectAsync(budget.Token).ConfigureAwait(false);
            if (!InstancePipePeer.IsTrusted(client.SafePipeHandle, receiver: false))
                throw new InstanceActivationRejectedException();
            await client.WriteAsync(frame, budget.Token).ConfigureAwait(false);
            await client.ReadExactlyAsync(frame.AsMemory(0, 1), budget.Token).ConfigureAwait(false);
            if (frame[0] != 1)
                throw new InstanceActivationRejectedException();
        }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException ||
            ex is IOException and not InstanceActivationRejectedException ||
            ex is OperationCanceledException && !caller.IsCancellationRequested)
        {
            // Delivery may already have happened. Do not retry the same message after writing.
            throw new InstanceActivationRejectedException();
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    private static bool ValidMessage(InstanceMessage message) =>
        message.Argument.Length <= NexusOAuthProtocol.MaxCallbackLength &&
        message.Argument.All(c => c <= '\u007e' && !char.IsControl(c)) && message.Kind switch
        {
            InstanceActivationKind.Activate => message.Argument.Length == 0,
            InstanceActivationKind.NexusDownload => DownloaderLinkParser.TryParseNxm(message.Argument, out _),
            InstanceActivationKind.NexusOAuth => NexusOAuthProtocol.TryParseCallback(message.Argument, out _),
            _ => false
        };

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _stop ??= StopCoreAsync();
            return _stop.WaitAsync(cancellationToken);
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            if (_listenerCancellation is not null)
                await _listenerCancellation.CancelAsync().ConfigureAwait(false);
            if (_listener is not null)
                await _listener.ConfigureAwait(false);
        }
        finally
        {
            _listenerCancellation?.Dispose();
            _mutex?.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

internal sealed class InstanceActivationRejectedException() :
    IOException("The running RipperWorks instance could not accept the activation.");
