using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WinBackground;

namespace RightHandBackup;

/// <summary>What one mirror did, or would do.</summary>
public sealed record MirrorResult(string Name, int Copied, long CopiedBytes, int Deleted, int Unchanged, IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Blocked);

/// <summary>[[mirror]] and [bundle] (0.5.0): the two one-way copies of a whole folder, beside the snapshots.</summary>
public static class Copies
{
    /// <summary>The note at the top of every copy, so nobody edits it by mistake.</summary>
    public const string ReadMe = "READ-ME-this-is-a-copy.txt";

    /// <summary>A file part-written by a run that stopped: removed at the next one, and not counted as a deletion.</summary>
    public const string PartialSuffix = ".rhb-partial";

    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
    };

    internal sealed record Entry(string Relative, string Full, long Size, DateTime ModifiedUtc);

    internal sealed record Walk(Dictionary<string, Entry> Files, HashSet<string> Folders, List<string> Blocked, int Links);

    /// <summary>Every file below a folder, less the excluded ones and those <see cref="RightHandBackup.Blocked"/>
    /// refuses. Links and junctions are never followed (counted in <c>Links</c>). Keys are relative, "/" between
    /// folders, and ignore case as Windows does.</summary>
    internal static Walk List(string root, IReadOnlyList<Glob> exclude, bool skipCopyFiles)
    {
        var files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = new List<string>();
        var links = 0;
        void Go(DirectoryInfo folder, string prefix)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos("*", OneLevel))
            {
                var relative = prefix + entry.Name;
                if (entry.LinkTarget is not null)
                {
                    links++;
                    continue;
                }
                if (exclude.Any(g => g.IsMatch(relative)))
                    continue;
                if (skipCopyFiles && prefix.Length == 0 && string.Equals(entry.Name, ReadMe, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (RightHandBackup.Blocked.Why(relative) is not null)
                {
                    blocked.Add(relative);
                    continue;
                }
                if (entry is DirectoryInfo sub)
                {
                    folders.Add(relative);
                    Go(sub, relative + "/");
                }
                else if (entry is FileInfo file)
                    files[relative] = new Entry(relative, file.FullName, file.Length, file.LastWriteTimeUtc);
            }
        }
        if (Directory.Exists(root))
            Go(new DirectoryInfo(root), "");
        return new Walk(files, folders, blocked, links);
    }

    private static bool Same(Entry a, Entry b) =>
        a.Size == b.Size && Math.Abs((a.ModifiedUtc - b.ModifiedUtc).TotalSeconds) < 1;

    /// <summary>Bring the copy in line with the folder: changed and new files copied (to a part-file, then moved over),
    /// files no longer in the folder deleted, empty folders removed. Nothing is ever written into the folder itself.
    /// Stops before changing anything if the folder is missing or empty while the copy isn't, if the files come to more
    /// than max_mb, or if more than max_deletes would be deleted (unless <paramref name="allowDeletes"/>).</summary>
    public static MirrorResult Mirror(Mirror m, bool dryRun, bool allowDeletes, Action<TimeSpan> sleep)
    {
        if (!Directory.Exists(m.Folder))
            throw new InvalidOperationException($"mirror {m.Name}: {m.Folder} isn't there, so the copy was left as it is.");
        var source = List(m.Folder, m.Exclude, skipCopyFiles: false);
        var copy = List(m.To, [], skipCopyFiles: true);
        var bytes = source.Files.Values.Sum(f => f.Size);
        if (bytes > (long)m.MaxMb * 1024 * 1024)
            throw new Cli.SafetyStop($"mirror {m.Name}: the folder comes to {Backup.Size(bytes)}, over max_mb ({m.MaxMb}), so the copy was "
                                     + "left as it is: something big has been added, or an exclude is missing.");
        var partials = copy.Files.Keys.Where(k => k.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase)).ToList();
        var gone = copy.Files.Keys.Where(k => !source.Files.ContainsKey(k) && !partials.Contains(k)).ToList();
        if (!allowDeletes && copy.Files.Count > 0)
        {
            if (source.Files.Count == 0)
                throw new Cli.SafetyStop($"mirror {m.Name}: {m.Folder} has no files, but the copy has {copy.Files.Count}, so nothing was deleted. "
                                         + "If that's expected, run `right-hand-backup run --allow-deletes` by hand.");
            if (gone.Count > m.MaxDeletes)
                throw new Cli.SafetyStop($"mirror {m.Name}: {gone.Count} files would be deleted from the copy, over max_deletes ({m.MaxDeletes}), "
                                         + $"so the copy was left as it is (first few: {string.Join(", ", gone.Order(StringComparer.OrdinalIgnoreCase).Take(5))}). "
                                         + "If the deletions are expected, run `right-hand-backup run --allow-deletes` by hand.");
        }

        var toCopy = source.Files.Values.Where(f => !copy.Files.TryGetValue(f.Relative, out var c) || !Same(f, c))
            .OrderBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).ToList();
        var unchanged = source.Files.Count - toCopy.Count;
        var skipped = new List<string>();
        long copiedBytes = 0;
        var copied = 0;
        if (dryRun)
            return new MirrorResult(m.Name, toCopy.Count, toCopy.Sum(f => f.Size), gone.Count, unchanged, skipped, source.Blocked);

        Directory.CreateDirectory(m.To);
        var readMe = Path.Combine(m.To, ReadMe);
        var note = $"This folder is a copy of {m.Folder}, kept in step by right-hand-backup each time it runs.\r\n"
                   + "Anything changed or added here is overwritten or deleted at its next run, and never reaches the original:\r\n"
                   + "change the original instead.\r\n";
        if (!File.Exists(readMe) || File.ReadAllText(readMe) != note)
            Backup.WithRetries(() => File.WriteAllText(readMe, note, new UTF8Encoding(false)), sleep);

        foreach (var f in toCopy)
        {
            var target = Path.Combine(m.To, f.Relative.Replace('/', '\\'));
            var part = target + PartialSuffix;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var input = new FileStream(f.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                File.SetLastWriteTimeUtc(part, f.ModifiedUtc);
                if (File.Exists(target))
                    ClearReadOnly(target);
                AtomicFile.Replace(part, target, $"the copy of {f.Relative}", sleep);
                copied++;
                copiedBytes += f.Size;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{f.Relative} ({error.Message.TrimEnd()})");
                TryDelete(part);
            }
        }

        foreach (var relative in gone.Concat(partials))
        {
            var path = Path.Combine(m.To, relative.Replace('/', '\\'));
            try
            {
                Backup.WithRetries(() =>
                {
                    ClearReadOnly(path);
                    File.Delete(path);
                }, sleep);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{relative} (not deleted: {error.Message.TrimEnd()})");
            }
        }

        // Folders the original no longer has, deepest first, once they're empty.
        foreach (var folder in copy.Folders.Where(f => !source.Folders.Contains(f)).OrderByDescending(f => f.Length))
        {
            var path = Path.Combine(m.To, folder.Replace('/', '\\'));
            try
            {
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                {
                    ClearReadOnly(path);
                    Directory.Delete(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // left for the next run: an empty folder costs nothing
            }
        }
        return new MirrorResult(m.Name, copied, copiedBytes, gone.Count, unchanged, skipped, source.Blocked);
    }

    private static void ClearReadOnly(string path)
    {
        var info = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
        if (info.Exists && (info.Attributes & FileAttributes.ReadOnly) != 0)
            info.Attributes &= ~FileAttributes.ReadOnly;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // removed at the next run
        }
    }

    // ---- bundle ----

    /// <summary>Runs git in a folder with the arguments, returning its exit code, output and errors.</summary>
    public delegate Completed GitRunner(string folder, IReadOnlyList<string> args, TimeSpan timeout);

    /// <summary>git on the PATH, by its full path (never the program's own folder or the current one), or null.</summary>
    public static string? FindGit(Func<string, string?> env)
    {
        foreach (var folder in (env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(folder.Trim().Trim('"'), "git.exe");
                if (Path.IsPathRooted(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (ArgumentException)
            {
                // a PATH entry a path can't hold
            }
        }
        return null;
    }

    public static GitRunner DefaultGit(Func<string, string?> env) => (folder, args, timeout) =>
    {
        var git = FindGit(env) ?? throw new InvalidOperationException("git isn't on the PATH, so the bundle wasn't made.");
        return Shell.Run(git, ["-C", folder, .. args], timeout, utf8: true);
    };

    /// <summary>What the bundle step did: written (with its size and seconds), or why not.</summary>
    public sealed record BundleResult(bool Written, string Line);

    /// <summary>At most once a calendar day, and only if the repo's refs have changed since the last bundle (or the
    /// file has gone): <c>git bundle create --all</c> to a file in <paramref name="work"/>, <c>git bundle verify</c>,
    /// then copied beside the destination and moved over it. Any failure leaves the last bundle as it was.</summary>
    public static BundleResult Bundle(GitBundle b, JsonObject state, DateTime now, string work, GitRunner git, bool dryRun,
        Action<TimeSpan> sleep, Func<DateTime>? clock = null)
    {
        clock ??= () => DateTime.Now;
        var record = state["bundle"] as JsonObject;
        var last = (string?)record?["at"] is { } at && DateTime.TryParse(at, En, DateTimeStyles.None, out var t) ? t : (DateTime?)null;
        var exists = File.Exists(b.To);
        if (exists && last is { } l && l.Date == now.Date)
            return new BundleResult(false, $"bundle: already made today ({l:HH:mm}).");
        var refs = git(b.Repo, ["show-ref", "--head"], TimeSpan.FromMinutes(2));
        if (refs.ExitCode != 0)
            throw new InvalidOperationException($"bundle: couldn't read {b.Repo}'s refs (git show-ref: {(refs.StandardError.Trim() is { Length: > 0 } e ? e : "exit " + refs.ExitCode)}), so the bundle wasn't made.");
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(refs.StandardOutput)));
        if (exists && (string?)record?["refs"] == fingerprint)
            return new BundleResult(false, "bundle: no new commits since the last one.");
        if (dryRun)
            return new BundleResult(false, exists ? $"bundle: would replace {b.To} (new commits since the last one)." : $"bundle: would write {b.To} (none yet).");

        Directory.CreateDirectory(work);
        var local = Path.Combine(work, "bundle" + PartialSuffix);
        TryDelete(local);
        var started = clock();
        try
        {
            var made = git(b.Repo, ["bundle", "create", local, "--all"], TimeSpan.FromMinutes(20));
            if (made.ExitCode != 0 || !File.Exists(local))
                throw new InvalidOperationException($"bundle: git bundle create failed ({Last(made)}), so the last bundle was kept.");
            var verified = git(b.Repo, ["bundle", "verify", local], TimeSpan.FromMinutes(20));
            if (verified.ExitCode != 0)
                throw new InvalidOperationException($"bundle: the new bundle didn't pass git bundle verify ({Last(verified)}), so the last bundle was kept.");
            var size = new FileInfo(local).Length;
            Directory.CreateDirectory(Path.GetDirectoryName(b.To)!);
            var beside = b.To + PartialSuffix;
            Backup.WithRetries(() => File.Copy(local, beside, overwrite: true), sleep);
            if (exists)
                ClearReadOnly(b.To);
            AtomicFile.Replace(beside, b.To, "the git bundle", sleep);
            var seconds = (clock() - started).TotalSeconds;
            state["bundle"] = new JsonObject
            {
                ["at"] = now.ToString("yyyy-MM-ddTHH:mm:ss", En),
                ["refs"] = fingerprint,
                ["bytes"] = size,
            };
            return new BundleResult(true, $"bundle: {Backup.Size(size)}, checked, written to {b.To} in {seconds.ToString("0", En)} s.");
        }
        finally
        {
            TryDelete(local);
            TryDelete(b.To + PartialSuffix);
        }
    }

    private static string Last(Completed c) =>
        (c.StandardError.Trim() is { Length: > 0 } e ? e.Split('\n')[^1].Trim() : null) ?? $"exit {c.ExitCode}";
}
