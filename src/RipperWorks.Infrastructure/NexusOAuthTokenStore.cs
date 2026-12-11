using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace RipperWorks.Infrastructure;

internal sealed class NexusStoredSession(string refresh, string subject)
{
    internal string Refresh { get; } = refresh;
    internal string Subject { get; } = subject;
}

internal interface INexusOAuthTokenStore
{
    NexusStoredSession? Read();
    void Save(NexusStoredSession session);
    void Delete();
}

internal sealed class NexusOAuthTokenStore(string dataRoot) : INexusOAuthTokenStore
{
    internal const string DirectoryName = "NexusOAuth";
    private const int MaximumBytes = 64 * 1024;
    private const string StagingPrefix = "session-write-";
    private readonly string _directory = Path.Combine(Path.GetFullPath(dataRoot), DirectoryName);
    private string SessionPath => Path.Combine(_directory, "session.dpapi");

    public NexusStoredSession? Read()
    {
        if (!CheckDirectory(create: false))
            return null;
        DeleteStaging();
        if (!CheckFile(SessionPath))
            return null;
        using var stream = new FileStream(SessionPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumBytes)
            throw new CryptographicException("Invalid protected Nexus session size.");
        var encrypted = new byte[checked((int)stream.Length)];
        stream.ReadExactly(encrypted);
        if (stream.ReadByte() != -1)
            throw new CryptographicException("Invalid protected Nexus session size.");
        var decoded = WindowsNexusDataProtection.Transform(encrypted, protect: false, MaximumBytes);
        try
        {
            using var json = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = 3 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(new[] { "refresh", "subject", "version" }, StringComparer.Ordinal) == false ||
                !root.GetProperty("version").TryGetInt32(out var version) || version != 1 ||
                !NexusOAuthEndpoint.ValidRefresh(root.GetProperty("refresh").GetString()) ||
                root.GetProperty("subject").GetString() is not { Length: > 0 and <= 512 } subject ||
                subject.Any(char.IsControl))
                throw new CryptographicException("Invalid protected Nexus session shape.");
            return new NexusStoredSession(root.GetProperty("refresh").GetString()!, subject);
        }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    public void Save(NexusStoredSession session)
    {
        CheckDirectory(create: true);
        CheckFile(SessionPath);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, refresh = session.Refresh, subject = session.Subject
        });
        byte[] encrypted;
        try { encrypted = WindowsNexusDataProtection.Transform(encoded, protect: true, MaximumBytes); }
        finally { CryptographicOperations.ZeroMemory(encoded); }

        var pending = Path.Combine(_directory, StagingPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                created = true;
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            CheckFile(pending);
            File.Move(pending, SessionPath, overwrite: true);
            created = false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (created)
                File.Delete(pending);
        }
    }

    public void Delete()
    {
        if (!CheckDirectory(create: false))
            return;
        if (CheckFile(SessionPath))
            File.Delete(SessionPath);
        DeleteStaging();
        if (CheckFile(SessionPath))
            throw new IOException("Protected Nexus session was not removed.");
    }

    private void DeleteStaging()
    {
        foreach (var pending in StagingFiles())
        {
            if (CheckFile(pending))
                File.Delete(pending);
        }
        if (StagingFiles().Any())
            throw new IOException("Protected Nexus session staging was not removed.");
    }

    private IEnumerable<string> StagingFiles() =>
        Directory.EnumerateFileSystemEntries(_directory, StagingPrefix + "*.tmp").Where(candidate =>
        {
            var name = Path.GetFileName(candidate);
            return name.StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[StagingPrefix.Length..^4], "N", out _);
        });

    private bool CheckDirectory(bool create)
    {
        var directory = new DirectoryInfo(_directory);
        for (var parent = directory.Parent; parent is not null; parent = parent.Parent)
        {
            if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Unsafe Nexus credential path.");
        }
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new UnauthorizedAccessException();
        if (!directory.Exists)
        {
            if (!create)
                return false;
            var security = new DirectorySecurity();
            security.SetOwner(sid);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            directory.Create(security);
            directory.Refresh();
        }
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Unsafe Nexus credential directory.");
        var acl = directory.GetAccessControl();
        if (!acl.AreAccessRulesProtected || !OwnedBy(acl, sid))
            throw new UnauthorizedAccessException("Unsafe Nexus credential access.");
        return true;
    }

    private static bool CheckFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Unsafe Nexus credential file.");
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } sid || !OwnedBy(new FileInfo(path).GetAccessControl(), sid))
            throw new UnauthorizedAccessException("Unsafe Nexus credential access.");
        return true;
    }

    private static bool OwnedBy(FileSystemSecurity acl, SecurityIdentifier sid)
    {
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        return sid.Equals(acl.GetOwner(typeof(SecurityIdentifier))) && rules.Count == 1 &&
               rules[0] is FileSystemAccessRule rule && sid.Equals(rule.IdentityReference) &&
               rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FileSystemRights.FullControl;
    }
}

internal static class WindowsNexusDataProtection
{
    private const uint UiForbidden = 1; // No LocalMachine flag; scoped to the Windows user.

    internal static byte[] Transform(byte[] bytes, bool protect, int maximum)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var output = default(Blob);
        try
        {
            var input = new Blob { Length = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            var success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!success || output.Data == IntPtr.Zero || output.Length is <= 0 || output.Length > maximum)
                throw new CryptographicException("Windows could not protect or read the Nexus session.");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                // The OS allocates this full output; clear plaintext before relinquishing it.
                if (!protect && output.Length > 0)
                    for (var i = 0; i < output.Length; i++)
                        Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal int Length;
        internal IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr block);
}
