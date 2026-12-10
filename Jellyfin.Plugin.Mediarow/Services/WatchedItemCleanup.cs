using Jellyfin.Plugin.Mediarow.Models;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Raised when cleanup fails partway through deleting a multi-file title after removing at least one .strm file.
/// </summary>
public sealed class PartialCleanupException(
    string message,
    Exception innerException,
    IReadOnlyList<string> deletedStreams,
    bool allStreamsDeleted) : IOException(message, innerException)
{
    public IReadOnlyList<string> DeletedStreams { get; } = deletedStreams;

    public bool AllStreamsDeleted { get; } = allStreamsDeleted;
}

public static class WatchedItemCleanup
{
    public static bool CanRemoveMovie(bool enabled, IReadOnlyList<bool> watchedByUsers, bool inUse, bool favorite) =>
        enabled && !inUse && !favorite && watchedByUsers.Count > 0 && watchedByUsers.All(watched => watched);

    public static bool CanRemoveSeries(
        bool enabled, SeriesStatus? status, IReadOnlyList<bool> watchedEpisodes,
        bool inUse, bool favorite, bool hasFutureEpisodes) =>
        enabled && status == SeriesStatus.Ended && !inUse && !favorite && !hasFutureEpisodes &&
        watchedEpisodes.Count > 0 && watchedEpisodes.All(watched => watched);

    public static IReadOnlyList<string> GetOwnedFiles(
        string persistentRoot, string titlePath, bool isSeries, IReadOnlyList<string> indexedStreams)
        => GetOwnedFilesInLibrary(Path.Combine(persistentRoot, isSeries ? "tv" : "movies"), titlePath, isSeries, indexedStreams);

    public static IReadOnlyList<string> GetOwnedFilesInLibrary(
        string libraryPath, string titlePath, bool isSeries, IReadOnlyList<string> indexedStreams)
    {
        if (!Path.IsPathFullyQualified(libraryPath) || !Path.IsPathFullyQualified(titlePath) ||
            indexedStreams.Count == 0)
        {
            return [];
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryPath));
        string title = Path.TrimEndingDirectorySeparator(Path.GetFullPath(titlePath));
        string? category = Path.GetDirectoryName(title);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (category == null || !string.Equals(category, root, comparison) ||
            !Directory.Exists(title))
        {
            return [];
        }

        // Never follow a junction/symlink, including one above the configured root.
        for (DirectoryInfo? directory = new(title); directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return [];
            }
        }

        var directories = new List<string> { title };
        foreach (string directory in Directory.EnumerateDirectories(title))
        {
            if (!isSeries || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(directory), @"^Season \d+$"))
            {
                return [];
            }
            if (Directory.EnumerateDirectories(directory).Any())
            {
                return [];
            }
            directories.Add(directory);
        }

        var streams = new List<string>();
        var filesToDelete = new List<string>();
        foreach (string directory in directories)
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    return [];
                }

                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension == ".strm")
                {
                    if ((!isSeries && !string.Equals(directory, title, comparison)) ||
                        (isSeries && string.Equals(directory, title, comparison)) ||
                        new FileInfo(file).Length > 4096 ||
                        !StrmMarker.IsMarker(File.ReadAllText(file).Trim()))
                    {
                        return [];
                    }
                    streams.Add(file);
                    filesToDelete.Add(file);
                    string nfo = Path.ChangeExtension(file, ".nfo");
                    if (File.Exists(nfo))
                    {
                        filesToDelete.Add(nfo);
                    }
                }
                else if (extension is not (".nfo" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".srt" or ".vtt"))
                {
                    // A mixed folder may contain real media or user files: leave the entire title alone.
                    return [];
                }
            }

            if (isSeries)
            {
                string nfo = Path.Combine(directory, string.Equals(directory, title, comparison) ? "tvshow.nfo" : "season.nfo");
                if (File.Exists(nfo))
                {
                    filesToDelete.Add(nfo);
                }
            }
        }

        var indexed = new HashSet<string>(indexedStreams.Select(Path.GetFullPath), comparer);
        var streamSet = new HashSet<string>(streams, comparer);
        if (indexed.Count != indexedStreams.Count ||
            streams.Count == 0 ||
            (!isSeries && streams.Count != 1) ||
            !indexed.IsSupersetOf(streamSet))
        {
            return [];
        }

        // Allow recovery after an interrupted multi-file series deletion only when every missing indexed
        // .strm path belongs under this title directory and genuinely no longer exists on disk.
        string titlePrefix = title + Path.DirectorySeparatorChar;
        foreach (string missingStream in indexed)
        {
            if (streamSet.Contains(missingStream))
            {
                continue;
            }

            if (!isSeries || !missingStream.StartsWith(titlePrefix, comparison) || File.Exists(missingStream))
            {
                return [];
            }

            string orphanedNfo = Path.ChangeExtension(missingStream, ".nfo");
            if (File.Exists(orphanedNfo) && (File.GetAttributes(orphanedNfo) & FileAttributes.ReparsePoint) == 0)
            {
                filesToDelete.Add(orphanedNfo);
            }
        }

        return filesToDelete.Distinct(comparer).ToArray();
    }

    public static void DeleteOwnedFiles(
        string persistentRoot, string titlePath, bool isSeries, IReadOnlyList<string> indexedStreams)
        => DeleteOwnedFilesInLibrary(Path.Combine(persistentRoot, isSeries ? "tv" : "movies"), titlePath, isSeries, indexedStreams);

    public static void DeleteOwnedFilesInLibrary(
        string libraryPath, string titlePath, bool isSeries, IReadOnlyList<string> indexedStreams)
    {
        var files = GetOwnedFilesInLibrary(libraryPath, titlePath, isSeries, indexedStreams);
        if (files.Count == 0)
        {
            throw new InvalidOperationException("The title no longer consists solely of indexed Mediarow streams; cleanup was refused.");
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryPath));
        string title = Path.TrimEndingDirectorySeparator(Path.GetFullPath(titlePath));

        // Delete .strm files first so a mid-series failure never strips companion metadata while leaving
        // unmarked/orphaned state, and track removed streams so partial failures can be handled cleanly.
        var orderedFiles = files
            .OrderBy(file => string.Equals(Path.GetExtension(file), ".strm", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();
        int totalStreams = orderedFiles.Count(file =>
            string.Equals(Path.GetExtension(file), ".strm", StringComparison.OrdinalIgnoreCase));
        var deletedStreams = new List<string>(totalStreams);

        try
        {
            foreach (string file in orderedFiles)
            {
                EnsureSafeDeleteTarget(root, title);
                EnsureSafeDeleteTarget(root, file);
                File.Delete(file);
                if (string.Equals(Path.GetExtension(file), ".strm", StringComparison.OrdinalIgnoreCase))
                {
                    deletedStreams.Add(file);
                }
            }

            EnsureSafeDeleteTarget(root, title);
            foreach (string directory in Directory.EnumerateDirectories(title))
            {
                EnsureSafeDeleteTarget(root, title);
                EnsureSafeDeleteTarget(root, directory);
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }

            EnsureSafeDeleteTarget(root, title);
            if (!Directory.EnumerateFileSystemEntries(title).Any())
            {
                Directory.Delete(title);
            }
        }
        catch (Exception ex) when (deletedStreams.Count > 0 &&
            ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PartialCleanupException(
                $"Cleanup failed after deleting {deletedStreams.Count} of {totalStreams} stream file(s).",
                ex,
                deletedStreams,
                deletedStreams.Count == totalStreams);
        }
    }

    private static void EnsureSafeDeleteTarget(string normalizedRoot, string targetPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        if (!normalizedTarget.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidOperationException("Cleanup aborted: target path escaped the configured library root.");
        }

        if ((File.Exists(normalizedTarget) || Directory.Exists(normalizedTarget)) &&
            (File.GetAttributes(normalizedTarget) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Cleanup aborted: symlink or junction detected on target path.");
        }

        for (DirectoryInfo? directory = new(Path.GetDirectoryName(normalizedTarget) ?? normalizedTarget);
             directory != null;
             directory = directory.Parent)
        {
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Cleanup aborted: symlink or junction detected on ancestor directory.");
            }
        }
    }
}
