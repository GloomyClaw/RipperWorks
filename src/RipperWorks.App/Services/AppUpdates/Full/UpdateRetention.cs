using System.IO;
using System.Security.Cryptography;

namespace RipperWorks.App.Services.AppUpdates;

internal sealed class UpdateTransactionLimitException() : IOException("UpdateTransactionLimit");
internal sealed class UpdateRecoveryPendingException() : IOException("UpdateRecoveryPending");

// The caller holds the lock for the entire transaction family. A durable, exact, bounded
// deletion plan is only created after the owning lifecycle has proved completion and inventory.
internal static class UpdateRetention
{
    private const int MaximumPlanBytes = 2 * 1024 * 1024;
    private const int MaximumPaths = 8192;

    internal sealed record Plan(string Owner, UpdateFile[] Files, string[] Directories);

    internal static async Task RetireAsync(string root, IReadOnlyDictionary<string, UpdateFile> expected,
        IReadOnlySet<string> allowedDirectories, CancellationToken token, Action<string>? afterDelete = null)
    {
        var planPath = Receipt(root);
        if (File.Exists(planPath))
            throw new InvalidDataException("UpdateRetirementAlreadyStarted");
        var inventory = await InspectAsync(root, token).ConfigureAwait(false);
        if (inventory.Files.Length != expected.Count ||
            inventory.Files.Any(file => !expected.TryGetValue(file.Path, out var item) || item != file) ||
            inventory.Directories.Any(name => !allowedDirectories.Contains(name)))
            throw new InvalidDataException("UpdateRetirementUnknownContent");
        UpdateDisk.Record(planPath, inventory, maximum: MaximumPlanBytes);
        await ResumeAsync(root, token, afterDelete).ConfigureAwait(false);
    }

    internal static bool HasPlan(string root) => File.Exists(UpdateLocalPath.Require(Receipt(root)));

    internal static async Task ResumeAsync(string root, CancellationToken token, Action<string>? afterDelete = null)
    {
        var planPath = Receipt(root);
        var plan = UpdateDisk.Read<Plan>(planPath, MaximumPlanBytes);
        var current = await InspectAsync(root, token).ConfigureAwait(false);
        if (plan.Owner != current.Owner || plan.Files is null || plan.Directories is null ||
            plan.Files.Length + plan.Directories.Length > MaximumPaths)
            throw new InvalidDataException("UpdateRetirementOwner");
        var known = plan.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var directories = plan.Directories.ToHashSet(StringComparer.Ordinal);
        if (current.Files.Any(file => !known.TryGetValue(file.Path, out var item) || item != file) ||
            current.Directories.Any(item => !directories.Contains(item)))
            throw new InvalidDataException("UpdateRetirementChanged");

        foreach (var file in current.Files)
        {
            token.ThrowIfCancellationRequested();
            var path = Entry(root, file.Path);
            // Validate again right at deletion, never recursively delete a directory.
            if (await DescribeAsync(path, file.Path, token).ConfigureAwait(false) != file)
                throw new InvalidDataException("UpdateRetirementChanged");
            File.Delete(path);
            afterDelete?.Invoke(file.Path);
        }
        foreach (var name in current.Directories.OrderByDescending(name => name.Length))
            Directory.Delete(Entry(root, name));
        Directory.Delete(UpdateLocalPath.Require(root));
        File.Delete(UpdateLocalPath.Require(planPath));
    }

    internal static HashSet<string> Ancestors(IEnumerable<string> files)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
            for (var index = file.LastIndexOf('/'); index > 0; index = file.LastIndexOf('/', index - 1))
                paths.Add(file[..index]);
        return paths;
    }

    internal static async Task<UpdateFile> DescribeAsync(string path, string name, CancellationToken token)
    {
        await using var stream = File.OpenRead(UpdateLocalPath.Require(path));
        return new(name, stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
    }

    internal static string Entry(string root, string relative)
    {
        var path = UpdateLocalPath.Require(Path.Combine(root, relative.Replace('/', '\\')));
        if (!UpdateLocalPath.Contains(root, path) || string.Equals(root, path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("UpdateRetirementPath");
        return path;
    }

    private static string Receipt(string root) => Path.Combine(Path.GetDirectoryName(root)!, ".retire-" + Path.GetFileName(root) + ".json");

    private static async Task<Plan> InspectAsync(string root, CancellationToken token)
    {
        var files = new List<UpdateFile>();
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(UpdateLocalPath.Require(root));
        while (pending.TryPop(out var folder))
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(UpdateLocalPath.Require(folder)))
            {
                token.ThrowIfCancellationRequested();
                if (files.Count + directories.Count >= MaximumPaths)
                    throw new InvalidDataException("UpdateRetirementLimit");
                var name = Path.GetRelativePath(root, item).Replace('\\', '/');
                var path = Entry(root, name);
                if (Directory.Exists(path))
                {
                    directories.Add(name);
                    pending.Push(path);
                }
                else
                    files.Add(await DescribeAsync(path, name, token).ConfigureAwait(false));
            }
        }
        return new(Path.GetFileName(root), files.ToArray(), directories.ToArray());
    }
}
