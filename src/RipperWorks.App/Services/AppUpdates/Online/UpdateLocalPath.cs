using System.IO;

namespace RipperWorks.App.Services.AppUpdates;

internal static class UpdateLocalPath
{
    internal static string Require(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException("UpdatePath");

        var chain = new Stack<string>();
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            chain.Push(part);
        foreach (var part in chain)
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("UpdateReparse");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                break;
            }
        }
        return path;
    }

    internal static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    internal static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal);
    }
}
