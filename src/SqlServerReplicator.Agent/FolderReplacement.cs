using System.Diagnostics;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Replaces the agent's program files with a newer version's, completely or not at all. The new files are copied next to
/// the folder while the service still runs. Then the old ones move aside and the new ones in, file by file: Windows lets a
/// file be moved that it won't let anybody overwrite, such as a DLL that Event Viewer has loaded. A file that is really
/// locked (by a virus scanner or a backup) gets some seconds; after that everything goes back.
/// </summary>
/// <remarks>
/// Afterwards the folder holds exactly the new version's files. Leftovers aren't harmless: a version that shipped its own
/// .NET runtime leaves hostfxr.dll, and a version that uses the computer's runtime then takes itself for self-contained
/// and won't start. The folder holds only the agent's program files; its data is in ProgramData.
/// </remarks>
internal sealed class FolderReplacement
{
    private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(15);

    private readonly string _folder;
    private readonly string _new;
    private readonly string _old;
    private readonly bool _isNeeded;
    private readonly TimeSpan _patience;
    private readonly List<(string From, string To)> _moved = [];

    private FolderReplacement(string folder, bool isNeeded, TimeSpan patience)
    {
        _folder = folder;
        _isNeeded = isNeeded;
        _patience = patience;
        _new = FreeName(folder + ".new");
        _old = FreeName(folder + ".old");
    }

    /// <summary>
    /// Copies the files of <paramref name="from"/> next to <paramref name="folder"/>, which doesn't change yet. When both
    /// are the same folder, there's nothing to replace and the other steps do nothing.
    /// </summary>
    public static FolderReplacement Prepare(string from, string folder, TimeSpan? patience = null)
    {
        from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(from));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (string.Equals(from, folder, StringComparison.OrdinalIgnoreCase))
        {
            return new FolderReplacement(folder, isNeeded: false, TimeSpan.Zero);
        }

        if (IsInside(from, folder) || IsInside(folder, from))
        {
            throw new InvalidOperationException(
                $"The agent can't be installed to {folder} from {from}: one folder is inside the other. Copy the installer's files to another place and run it from there.");
        }

        DeleteLeftovers(folder);
        var replacement = new FolderReplacement(folder, isNeeded: true, patience ?? DefaultPatience);
        try
        {
            foreach (var file in Files(from))
            {
                var target = Path.Combine(replacement._new, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(from, file), target);
            }
        }
        catch
        {
            TryDelete(replacement._new);
            throw;
        }

        return replacement;
    }

    /// <summary>Moves the old files aside and the new ones in. When one can't be moved, the old files are put back and the exception names it.</summary>
    public void Apply()
    {
        if (!_isNeeded)
        {
            return;
        }

        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var file in Files(_folder))
            {
                Move(Path.Combine(_folder, file), Path.Combine(_old, file), clock);
            }

            foreach (var file in Files(_new))
            {
                Move(Path.Combine(_new, file), Path.Combine(_folder, file), clock);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(Undo() is { } problem ? $"{ex.Message} {problem}" : ex.Message, ex);
        }

        DeleteEmptyFolders(_folder);
        TryDelete(_new);
    }

    /// <summary>Puts the old files back, also after <see cref="Apply"/> succeeded. Returns what couldn't be put back; null when all is as it was.</summary>
    public string? Undo()
    {
        var clock = Stopwatch.StartNew();
        var failed = new List<string>();
        foreach (var (from, to) in Enumerable.Reverse(_moved).ToList())
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(from)!);
                Retry(() => File.Move(to, from), clock);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(Path.GetFileName(from));
            }
        }

        _moved.Clear();
        DeleteEmptyFolders(_folder);
        TryDelete(_new);
        if (failed.Count > 0)
        {
            return $"{failed.Count} file(s) couldn't be put back, for example {failed[0]}. The old files are in {_old}: move them to {_folder}, or install the agent again.";
        }

        TryDelete(_old);
        return null;
    }

    /// <summary>Deletes the old files. One that is still in use is left for the next update or removal to delete.</summary>
    public void Finish()
    {
        _moved.Clear();
        TryDelete(_new);
        TryDelete(_old);
    }

    /// <summary>Deletes what earlier updates couldn't, as far as possible.</summary>
    public static void DeleteLeftovers(string folder)
    {
        var (parent, name) = (Path.GetDirectoryName(folder)!, Path.GetFileName(folder));
        if (!Directory.Exists(parent))
        {
            return;
        }

        foreach (var leftover in Directory.GetDirectories(parent, name + ".new*").Concat(Directory.GetDirectories(parent, name + ".old*")))
        {
            TryDelete(leftover);
        }
    }

    /// <summary>Deletes a folder. A file that is in use gets some seconds. Returns why it's still there; null when it's gone.</summary>
    public static string? Delete(string folder, TimeSpan? patience = null)
    {
        var clock = Stopwatch.StartNew();
        while (TryDelete(folder) is { } problem)
        {
            if (clock.Elapsed >= (patience ?? DefaultPatience))
            {
                return problem;
            }

            Thread.Sleep(RetryDelay);
        }

        return null;
    }

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private void Move(string from, string to, Stopwatch clock)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        try
        {
            Retry(() => File.Move(from, to), clock);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows doesn't say which file it was about.
            throw new IOException($"{Path.Combine(_folder, Path.GetFileName(from))} can't be replaced: {ex.Message} Close the program that uses it " +
                                  "(a virus scanner or a backup, for example) and try again.", ex);
        }

        _moved.Add((from, to));
    }

    /// <summary>One clock for all files, so many locked ones don't add up to minutes with the service stopped.</summary>
    private void Retry(Action action, Stopwatch clock)
    {
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException and not (FileNotFoundException or DirectoryNotFoundException) or UnauthorizedAccessException &&
                                       clock.Elapsed < _patience)
            {
                Thread.Sleep(RetryDelay);
            }
        }
    }

    private static List<string> Files(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).ToList()
            : [];

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name, or the name with a number when a leftover that can't be deleted has it.</summary>
    private static string FreeName(string path)
    {
        var free = path;
        for (var i = 2; Directory.Exists(free); i++)
        {
            free = path + i;
        }

        return free;
    }

    private static void DeleteEmptyFolders(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        // Deepest first, so a folder emptied by deleting its subfolders goes too.
        foreach (var empty in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).Append(folder)
                     .OrderByDescending(d => d.Length).Where(d => !Directory.EnumerateFileSystemEntries(d).Any()).ToList())
        {
            TryDelete(empty);
        }
    }

    /// <summary>Deletes as much of a folder as possible; returns why something is left. Of a link, only the link goes.</summary>
    private static string? TryDelete(string folder)
    {
        string? problem = null;
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists)
            {
                return null;
            }

            foreach (var item in directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ? [] : directory.GetFileSystemInfos())
            {
                problem = item is DirectoryInfo ? TryDelete(item.FullName) ?? problem : TryDeleteFile(item) ?? problem;
            }

            if (problem is null)
            {
                directory.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem ??= $"{folder}: {ex.Message}";
        }

        return problem;
    }

    private static string? TryDeleteFile(FileSystemInfo file)
    {
        try
        {
            file.Attributes = FileAttributes.Normal;
            file.Delete();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{file.FullName}: {ex.Message}";
        }
    }
}
