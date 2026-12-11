using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RipperWorks.Infrastructure;

internal static class NexusOAuthRegistration
{
    private const string Scheme = "ripperworks";
    private const string Classes = @"Software\Classes";
    private const string Scope = Classes + @"\" + Scheme;
    private const string Choice = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\ripperworks\UserChoice";
    private const string Label = "URL:RipperWorks Nexus OAuth callback";
    private const string Owner = "RipperWorks.NexusOAuth.v1";
    private const string OwnerValue = "RipperWorksOwner";
    private static RegistryView Native => Environment.Is64BitOperatingSystem
        ? RegistryView.Registry64 : RegistryView.Registry32;

    // Called only on explicit sign-in, never at composition or startup.
    internal static bool Ensure() =>
        Environment.ProcessPath is { } executable && EnsureExecutable(executable, createOnly: false, out _);

    internal static bool EnsureExecutable(string exe, bool createOnly, out bool createdByCaller)
    {
        createdByCaller = false;
        try
        {
            if (!InstancePipePeer.IsUnelevated() || CommandFor(exe) is not { } expected || HasConflict())
                return false;
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, Native);
            using var classes = user.OpenSubKey(Classes, writable: true);
            if (classes is null)
                return false;
            using var existing = classes.OpenSubKey(Scheme, writable: true);
            if (existing is not null)
            {
                if (createOnly || !OwnedShape(existing, out var current))
                    return false;
                if (current != expected || ReadString(existing, "") != Label ||
                    ReadString(existing, "URL Protocol") != "")
                    WriteOwned(existing, expected);
            }
            else
            {
                var result = RegCreateKeyEx(classes.Handle, Scheme, 0, null, 0, 0x2001F,
                    IntPtr.Zero, out var created, out var disposition);
                using (created)
                {
                    if (result != 0 || disposition != 1)
                        return false; // A concurrent registration won; do not overwrite it.
                    using var root = RegistryKey.FromHandle(created, Native);
                    root.SetValue(OwnerValue, Owner, RegistryValueKind.String);
                    createdByCaller = true;
                    WriteOwned(root, expected);
                }
            }
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
            return IsEffective(expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException) { return false; }
    }

    // The controlled Shell validation removes only a registration it just created, never a reused one.
    internal static bool RemoveCreated(string exe)
    {
        if (CommandFor(exe) is not { } expected)
            return false;
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, Native);
        using var classes = user.OpenSubKey(Classes, writable: true);
        if (classes is null)
            return false;
        using (var entry = classes.OpenSubKey(Scheme))
            if (entry is null || !OwnedShape(entry, out var command) || (command is not null && command != expected))
                return false;
        classes.DeleteSubKeyTree(Scheme, throwOnMissingSubKey: false);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        using var remaining = classes.OpenSubKey(Scheme);
        return remaining is null;
    }

    internal static string? CommandFor(string exe) =>
        Path.IsPathFullyQualified(exe) && !exe.Any(c => c == '"' || char.IsControl(c)) &&
        string.Equals(Path.GetFileName(exe), "RipperWorks.exe", StringComparison.OrdinalIgnoreCase)
            ? $"\"{exe}\" \"%1\"" : null;

    internal static bool IsOwnedCommand(string? command)
    {
        const string suffix = "\" \"%1\"";
        if (command is null || command.Length <= 1 + suffix.Length || !command.StartsWith('"') ||
            !command.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        return CommandFor(command[1..^suffix.Length]) == command;
    }

    private static bool HasConflict()
    {
        foreach (var view in Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : [RegistryView.Registry32])
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var merged = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var choice = user.OpenSubKey(Choice);
            using var foreignMachine = machine.OpenSubKey(Scope);
            using var current = user.OpenSubKey(Scope);
            using var effective = merged.OpenSubKey(Scheme);
            if (choice is not null || foreignMachine is not null ||
                (current is not null && !OwnedShape(current, out _)) ||
                (effective is not null && (current is null || !OwnedShape(effective, out _))))
                return true;
        }
        return false;
    }

    private static bool IsEffective(string expected)
    {
        if (HasConflict())
            return false;
        using var merged = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, Native);
        using var key = merged.OpenSubKey(Scheme);
        if (key is null || ReadString(key, "URL Protocol") != "" || !OwnedShape(key, out var command) ||
            command != expected)
            return false;
        var resolved = new StringBuilder(4096);
        var count = (uint)resolved.Capacity;
        const uint flags = 0x1000 | 0x100 | 0x20; // is protocol, no fixups, no truncation
        return AssocQueryString(flags, 1, Scheme, "open", resolved, ref count) == 0 &&
               resolved.ToString() == expected;
    }

    private static void WriteOwned(RegistryKey root, string command)
    {
        root.SetValue("", Label, RegistryValueKind.String);
        root.SetValue("URL Protocol", "", RegistryValueKind.String);
        using var leaf = root.CreateSubKey(@"shell\open\command");
        leaf.SetValue("", command, RegistryValueKind.String);
    }

    private static bool OwnedShape(RegistryKey root, out string? command)
    {
        command = null;
        if (!Only(root.GetValueNames(), "", "URL Protocol", OwnerValue) ||
            ReadString(root, OwnerValue) != Owner || !MissingOr(root, "", Label) ||
            !MissingOr(root, "URL Protocol", "") || !Only(root.GetSubKeyNames(), "shell"))
            return false;
        using var shell = root.OpenSubKey("shell");
        if (shell is null) return true; // Recover interrupted writes only with the owner marker and known shape.
        if (shell.ValueCount != 0 || !Only(shell.GetSubKeyNames(), "open")) return false;
        using var open = shell.OpenSubKey("open");
        if (open is null) return true;
        if (open.ValueCount != 0 || !Only(open.GetSubKeyNames(), "command")) return false;
        using var leaf = open.OpenSubKey("command");
        if (leaf is null) return true;
        if (leaf.SubKeyCount != 0 || !Only(leaf.GetValueNames(), "")) return false;
        command = ReadString(leaf, "");
        return leaf.ValueCount == 0 || IsOwnedCommand(command);
    }

    private static bool Only(string[] actual, params string[] allowed) =>
        actual.All(name => allowed.Contains(name, StringComparer.OrdinalIgnoreCase));

    private static bool MissingOr(RegistryKey key, string name, string expected) =>
        !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) || ReadString(key, name) == expected;

    private static string? ReadString(RegistryKey key, string name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
        key.GetValueKind(name) == RegistryValueKind.String ? value : null;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr first, IntPtr second);

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint value, string assoc, string extra,
        StringBuilder result, ref uint count);

    [DllImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyEx(SafeRegistryHandle key, string path, uint reserved, string? type,
        uint options, int access, IntPtr security, out SafeRegistryHandle result, out uint disposition);
}
