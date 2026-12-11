using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RipperWorks.Infrastructure;

internal static class InstancePipePeer
{
    internal static bool IsTrusted(SafePipeHandle pipe, bool receiver)
    {
        try
        {
            var gotPid = receiver ? GetNamedPipeClientProcessId(pipe, out var pid)
                : GetNamedPipeServerProcessId(pipe, out pid);
            if (!gotPid || pid is 0 or > int.MaxValue)
                return false;
            using var own = Process.GetCurrentProcess();
            using var peer = Process.GetProcessById((int)pid);
            if (peer.SessionId != own.SessionId || peer.HasExited ||
                Environment.ProcessPath is not { } expected ||
                !string.Equals(peer.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase) ||
                !OpenProcessToken(peer.SafeHandle, 0x0008, out var token))
                return false;
            using (token)
            using (var remote = new WindowsIdentity(token.DangerousGetHandle()))
            using (var current = WindowsIdentity.GetCurrent())
            {
                return remote.User is { } sid && current.User?.Equals(sid) == true &&
                    Elevation(token) is { } elevation && elevation == Elevation(current.AccessToken) &&
                    Integrity(token) is { } integrity && Integrity(current.AccessToken) is { } ownIntegrity &&
                    integrity.Equals(ownIntegrity);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    internal static bool IsUnelevated()
    {
        using var user = WindowsIdentity.GetCurrent();
        return Elevation(user.AccessToken) == 0;
    }

    private static int? Elevation(SafeAccessTokenHandle token) =>
        GetTokenInformation(token, 20, out var value, sizeof(int), out var size) && size == sizeof(int)
            ? value : null;

    private static SecurityIdentifier? Integrity(SafeAccessTokenHandle token)
    {
        const int capacity = 512;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            if (!GetTokenBuffer(token, 25, buffer, capacity, out var size) || size <= IntPtr.Size || size > capacity)
                return null;
            var sid = Marshal.ReadIntPtr(buffer);
            var offset = sid.ToInt64() - buffer.ToInt64();
            return offset >= IntPtr.Size && offset <= size - 8 && offset + 8 + 4 * Marshal.ReadByte(sid, 1) <= size
                ? new SecurityIdentifier(sid) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int result,
        int length, out int returnedLength);

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenBuffer(SafeAccessTokenHandle token, int kind, IntPtr result,
        int length, out int returnedLength);
}
