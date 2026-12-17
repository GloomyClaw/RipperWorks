using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RipperWorks.App.Services.AppUpdates;

internal static class UpdateDisk
{
    internal const int MaximumControlBytes = 16 * 1024;
    internal static readonly JsonSerializerOptions StrictJson = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6
    };

    internal static string ControlRoot(string program)
    {
        var root = CanonicalProgram(program);
        var parent = Path.GetDirectoryName(root) ?? throw new InvalidDataException("UpdateProgramRoot");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        return UpdateLocalPath.Require(Path.Combine(parent, ".RipperWorks.Update-" + hash[..24]));
    }

    internal static string CanonicalProgram(string path)
    {
        path = UpdateLocalPath.Require(path);
        // A recovery descriptor was issued when the old path existed. During either rename
        // that exact long path can be absent, but it still names the same sibling workspace.
        if (!Directory.Exists(path))
            return path;
        var longName = new StringBuilder(32768);
        var length = GetLongPathName(path, longName, (uint)longName.Capacity);
        if (length == 0 || length >= longName.Capacity)
            throw new IOException("UpdateCanonicalPath");
        return UpdateLocalPath.Require(longName.ToString());
    }

    internal static bool IsPortableHost(string exe)
    {
        var root = Path.GetDirectoryName(exe)!;
        return string.Equals(Path.GetFileName(exe), "RipperWorks.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(root, InstalledUpdateInventory.Layout.Replace('/', '\\')));
    }

    internal static async Task<byte[]> ReadAsync(string path, int maximum, CancellationToken token)
    {
        await using var file = new FileStream(UpdateLocalPath.Require(path), FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is <= 0 || file.Length > maximum)
            throw new InvalidDataException("UpdateControlSize");
        var data = new byte[(int)file.Length];
        await file.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return data;
    }

    internal static T Read<T>(string path, int maximum = MaximumControlBytes)
    {
        using var file = new FileStream(UpdateLocalPath.Require(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 || file.Length > maximum)
            throw new InvalidDataException("UpdateControlSize");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return JsonSerializer.Deserialize<T>(bytes, StrictJson) ?? throw new InvalidDataException("UpdateControlShape");
    }

    internal static void Record<T>(string path, T value, bool overwrite = false, int maximum = MaximumControlBytes)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, StrictJson);
        if (data.Length > maximum)
            throw new InvalidDataException("UpdateControlSize");
        var candidate = UpdateLocalPath.Require(path + "." + Guid.NewGuid().ToString("N") + ".part");
        using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        Move(candidate, path, overwrite);
    }

    internal static void Move(string source, string destination, bool overwrite = false)
    {
        const uint writeThrough = 0x8;
        const uint replaceExisting = 0x1;
        if (!MoveFileEx(UpdateLocalPath.Require(source), UpdateLocalPath.Require(destination),
                writeThrough | (overwrite ? replaceExisting : 0)))
            throw new IOException("UpdateDurableMove", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static FileStream Lock(string path, FileAccess access, FileShare sharing, FileMode mode = FileMode.Open) =>
        new(UpdateLocalPath.Require(path), mode, access, sharing, 4096, FileOptions.None);

    internal static async Task CopyVerifiedAsync(string source, string target, IEnumerable<UpdateFile> files, CancellationToken token)
    {
        foreach (var item in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = item.Path.Replace('/', '\\');
            var inputPath = UpdateLocalPath.Require(Path.Combine(source, relative));
            var outputPath = UpdateLocalPath.Require(Path.Combine(target, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != item.Size)
                throw new InvalidDataException("UpdateCopySize");
            await using var output = new FileStream(UpdateLocalPath.Require(outputPath), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            output.Position = 0;
            if (output.Length != item.Size ||
                Convert.ToHexString(await SHA256.HashDataAsync(output, token).ConfigureAwait(false)) != item.Sha256)
                throw new InvalidDataException("UpdateCopyDigest");
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string target, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathName(string shortName, StringBuilder longName, uint size);
}
