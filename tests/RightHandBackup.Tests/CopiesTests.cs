using System.Diagnostics;
using System.Text.Json.Nodes;
using WinBackground;

namespace RightHandBackup.Tests;

/// <summary>[[mirror]] and [bundle] (0.5.0).</summary>
public sealed class CopiesTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("copies");
    private readonly string live, dest, folder, copy, bundle;
    private DateTime now = new(2026, 12, 18, 10, 0, 0);
    private readonly List<string> notes = [];
    private readonly List<string[]> gitCalls = [];
    private Copies.GitRunner? git;

    public CopiesTests()
    {
        live = Path.Combine(dir, "live");
        dest = Path.Combine(dir, "backup");
        folder = Path.Combine(dir, "folder");
        copy = Path.Combine(dir, "copy");
        bundle = Path.Combine(dest, "folder.bundle");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(live, "state.json"), "{}");
        Put("notes/a.md", "a");
        Put("notes/b.md", "b");
        Put("README.md", "hello");
        Put(".git/HEAD", "ref: refs/heads/main");
        Put(".claude/worktrees/x/file.md", "worktree");
        Put("tokens/msal-cache.json", "secret");
    }

    public void Dispose() => TestTemp.Delete(dir);

    private void Put(string relative, string text)
    {
        var path = Path.Combine(folder, relative.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Settings(string mirror = "", string bundleSection = "") => $"""
        destination = '{dest}'
        machine = "PC1"
        log_file = '{dir}\rhb.log'
        state_file = '{dir}\state.json'

        [[source]]
        name = "ea-state"
        folder = '{live}'
        include = ["*.json"]

        {mirror}
        {bundleSection}
        """;

    private string MirrorSection(string extra = "") => $"""
        [[mirror]]
        name = "folder"
        folder = '{folder}'
        to = '{copy}'
        exclude = [".git", "**/.git", ".claude/worktrees"]
        {extra}
        """;

    private string BundleSection => $"""
        [bundle]
        repo = '{folder}'
        to = '{bundle}'
        """;

    private (int Code, string Out, string Err) Run(string settings, params string[] args)
    {
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, settings);
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", path, .. args], new CliHost
        {
            Out = output, Err = errors, Env = name => name == "COMPUTERNAME" ? "PC1" : null, Now = () => now, Lock = false,
            Notify = (title, lines) => notes.Add(title + ": " + string.Join(" | ", lines)), Sleep = _ => { },
            Task = () => new FakeTask(), Git = git,
            Settling = new Settling(new NoWake(), () => DateTime.UtcNow, TimeSpan.Zero),
        });
        return (code, output.ToString(), errors.ToString());
    }

    private sealed class NoWake : IWakeSource
    {
        public DateTime? LastWakeUtc() => null;
        public DateTime? LogonUtc() => null;
    }

    private string[] CopyFiles() => Directory.Exists(copy)
        ? Directory.GetFiles(copy, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(copy, f).Replace('\\', '/')).Order().ToArray()
        : [];

    // ---- mirror ----

    [Fact]
    public void A_mirror_copies_the_folder_less_its_excludes_and_refused_files_with_a_note_at_the_top()
    {
        var (code, output, err) = Run(Settings(MirrorSection()), "run");
        Assert.True(code == 0, output + err);
        Assert.Equal(["READ-ME-this-is-a-copy.txt", "README.md", "notes/a.md", "notes/b.md"], CopyFiles());
        Assert.Contains("mirror folder: 3 copied", output);
        Assert.Contains("1 refused (tokens/msal-cache.json)", output);
        Assert.Contains(folder, File.ReadAllText(Path.Combine(copy, Copies.ReadMe)));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(folder, "notes", "a.md")), File.GetLastWriteTimeUtc(Path.Combine(copy, "notes", "a.md")));
    }

    [Fact]
    public void A_second_run_copies_nothing_then_only_what_changed_and_deletes_what_went()
    {
        Run(Settings(MirrorSection()), "run");
        var (_, again, _) = Run(Settings(MirrorSection()), "run");
        Assert.Contains("mirror folder: no change (3 files)", again);

        Put("notes/a.md", "a changed");
        File.Delete(Path.Combine(folder, "notes", "b.md"));
        Put("new/c.md", "c");
        var (code, output, _) = Run(Settings(MirrorSection()), "run");
        Assert.Equal(0, code);
        Assert.Contains("2 copied", output);
        Assert.Contains("1 deleted", output);
        Assert.Equal("a changed", File.ReadAllText(Path.Combine(copy, "notes", "a.md")));
        Assert.Equal(["READ-ME-this-is-a-copy.txt", "README.md", "new/c.md", "notes/a.md"], CopyFiles());
    }

    [Fact]
    public void Folders_the_original_no_longer_has_are_removed_from_the_copy()
    {
        Run(Settings(MirrorSection()), "run");
        Directory.Delete(Path.Combine(folder, "notes"), recursive: true);
        Run(Settings(MirrorSection()), "run");
        Assert.False(Directory.Exists(Path.Combine(copy, "notes")));
    }

    [Fact]
    public void A_dry_run_says_what_it_would_do_and_writes_nothing()
    {
        var (code, output, _) = Run(Settings(MirrorSection()), "run", "--dry-run");
        Assert.Equal(0, code);
        Assert.Contains("mirror folder: would copy 3 file(s)", output);
        Assert.False(Directory.Exists(copy));
    }

    [Fact]
    public void More_deletions_than_max_deletes_change_nothing_and_are_notified_at_once()
    {
        Run(Settings(MirrorSection("max_deletes = 1")), "run");
        File.Delete(Path.Combine(folder, "notes", "a.md"));
        File.Delete(Path.Combine(folder, "notes", "b.md"));
        Put("README.md", "changed");
        var (code, _, err) = Run(Settings(MirrorSection("max_deletes = 1")), "run");
        Assert.Equal(1, code);
        Assert.Contains("2 files would be deleted from the copy, over max_deletes (1)", err);
        Assert.Single(notes);
        Assert.Equal(["READ-ME-this-is-a-copy.txt", "README.md", "notes/a.md", "notes/b.md"], CopyFiles());
        Assert.Equal("hello", File.ReadAllText(Path.Combine(copy, "README.md")));

        var (allowed, output, _) = Run(Settings(MirrorSection("max_deletes = 1")), "run", "--allow-deletes");
        Assert.Equal(0, allowed);
        Assert.Contains("2 deleted", output);
    }

    [Fact]
    public void An_emptied_folder_never_empties_the_copy()
    {
        Run(Settings(MirrorSection()), "run");
        foreach (var f in new[] { "README.md", "notes/a.md", "notes/b.md" })
            File.Delete(Path.Combine(folder, f.Replace('/', '\\')));
        var (code, _, err) = Run(Settings(MirrorSection("max_deletes = 100")), "run");
        Assert.Equal(1, code);
        Assert.Contains("has no files, but the copy has 3", err);
        Assert.Equal(4, CopyFiles().Length);
    }

    [Fact]
    public void Over_max_mb_the_copy_is_left_as_it_is()
    {
        Put("big.bin", new string('x', 2 * 1024 * 1024));
        var (code, _, err) = Run(Settings(MirrorSection("max_mb = 1")), "run");
        Assert.Equal(1, code);
        Assert.Contains("over max_mb (1)", err);
        Assert.False(Directory.Exists(copy));
    }

    [Fact]
    public void Files_added_to_the_copy_are_deleted_and_a_left_part_file_is_cleared()
    {
        Run(Settings(MirrorSection()), "run");
        File.WriteAllText(Path.Combine(copy, "added-in-the-copy.md"), "x");
        File.WriteAllText(Path.Combine(copy, "README.md" + Copies.PartialSuffix), "half");
        var (_, output, _) = Run(Settings(MirrorSection()), "run");
        Assert.Contains("1 deleted", output);
        Assert.Equal(["READ-ME-this-is-a-copy.txt", "README.md", "notes/a.md", "notes/b.md"], CopyFiles());
    }

    [Fact]
    public void A_junction_in_the_folder_is_never_followed()
    {
        var elsewhere = Path.Combine(dir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "secret.md"), "x");
        var link = Path.Combine(folder, "link");
        var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, elsewhere]) { CreateNoWindow = true, UseShellExecute = false })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(link));
        Run(Settings(MirrorSection()), "run");
        Assert.DoesNotContain(CopyFiles(), f => f.Contains("secret"));
    }

    [Theory]
    [InlineData("inside")]
    [InlineData("around")]
    [InlineData("snapshots")]
    public void A_copy_that_would_overlap_its_folder_or_the_snapshots_is_refused(string where)
    {
        var to = where switch
        {
            "inside" => Path.Combine(folder, "copy"),
            "around" => dir,
            _ => Path.Combine(dest, "copy"),
        };
        var section = $"""
            [[mirror]]
            name = "folder"
            folder = '{folder}'
            to = '{to}'
            """;
        var (code, _, err) = Run(Settings(section), "run");
        Assert.Equal(2, code);
        Assert.Contains("overlap", err);
    }

    // ---- bundle ----

    private static string RealGit() => Copies.FindGit(Environment.GetEnvironmentVariable) ?? throw new InvalidOperationException("tests need git");

    private void Git(params string[] args)
    {
        var r = Shell.Run(RealGit(), ["-C", folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args],
            TimeSpan.FromMinutes(1), utf8: true);
        Assert.True(r.ExitCode == 0, r.StandardError);
    }

    private void Repo()
    {
        Directory.Delete(Path.Combine(folder, ".git"), recursive: true);
        Git("init", "-q", "-b", "main");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "first");
        var real = Copies.DefaultGit(Environment.GetEnvironmentVariable);
        git = (f, a, t) =>
        {
            gitCalls.Add([.. a]);
            return real(f, a, t);
        };
    }

    [Fact]
    public void The_bundle_is_written_checked_and_restorable_then_not_again_the_same_day()
    {
        Repo();
        var (code, output, err) = Run(Settings(bundleSection: BundleSection), "run");
        Assert.True(code == 0, output + err);
        Assert.Contains("bundle: ", output);
        Assert.Contains("checked, written to", output);
        Assert.True(File.Exists(bundle));
        Assert.Contains(gitCalls, c => c is ["bundle", "verify", ..]);
        Assert.False(File.Exists(bundle + Copies.PartialSuffix));

        var restored = Path.Combine(dir, "restored");
        var clone = Shell.Run(RealGit(), ["clone", "-q", bundle, restored], TimeSpan.FromMinutes(1), utf8: true);
        Assert.True(clone.ExitCode == 0, clone.StandardError);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(restored, "README.md")));

        Git("commit", "-q", "--allow-empty", "-m", "second");
        var (_, again, _) = Run(Settings(bundleSection: BundleSection), "run");
        Assert.Contains("already made today", again);
    }

    [Fact]
    public void The_next_day_a_bundle_is_written_only_if_there_are_new_commits()
    {
        Repo();
        Run(Settings(bundleSection: BundleSection), "run");
        now = now.AddDays(1);
        var (_, quiet, _) = Run(Settings(bundleSection: BundleSection), "run");
        Assert.Contains("no new commits since the last one", quiet);
        Git("commit", "-q", "--allow-empty", "-m", "second");
        var (_, busy, _) = Run(Settings(bundleSection: BundleSection), "run");
        Assert.Contains("checked, written to", busy);
        var state = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "state.json")))!;
        Assert.Equal("2026-12-19T10:00:00", (string?)state["bundle"]!["at"]);
    }

    [Fact]
    public void A_bundle_that_fails_its_check_never_replaces_the_last_one()
    {
        Repo();
        Run(Settings(bundleSection: BundleSection), "run");
        var before = File.ReadAllBytes(bundle);
        now = now.AddDays(1);
        Git("commit", "-q", "--allow-empty", "-m", "second");
        var real = git!;
        git = (f, a, t) => a is ["bundle", "verify", ..] ? new Completed(1, "", "error: bad bundle") : real(f, a, t);
        var (code, _, err) = Run(Settings(bundleSection: BundleSection), "run");
        Assert.Equal(1, code);
        Assert.Contains("didn't pass git bundle verify", err);
        Assert.Equal(before, File.ReadAllBytes(bundle));
        Assert.Empty(notes);   // notified on the third failure in a row, as a snapshot's failure is
    }

    [Fact]
    public void A_bundle_inside_its_repo_or_not_ending_bundle_is_refused()
    {
        var inside = $"""
            [bundle]
            repo = '{folder}'
            to = '{Path.Combine(folder, "x.bundle")}'
            """;
        Assert.Equal(2, Run(Settings(bundleSection: inside), "run").Code);
        var folderTo = $"""
            [bundle]
            repo = '{folder}'
            to = '{dest}'
            """;
        Assert.Contains("ending .bundle", Run(Settings(bundleSection: folderTo), "run").Err);
    }

    [Fact]
    public void A_mirror_failure_still_leaves_the_bundle_made()
    {
        Repo();
        var missing = $"""
            [[mirror]]
            name = "gone"
            folder = '{Path.Combine(dir, "not-there")}'
            to = '{copy}'
            """;
        var (code, _, err) = Run(Settings(missing, BundleSection), "run");
        Assert.Equal(1, code);
        Assert.Contains("isn't there", err);
        Assert.True(File.Exists(bundle));
    }
}
