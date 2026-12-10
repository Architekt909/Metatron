#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs a new regression test against the code it was written to catch, and requires it to fail there. A test that
// asserts around a behaviour (a constant, a string the library prints, a state the fixture never reaches) passes
// before the fix exists, and a first green run reads as confirmation when it is the warning sign. So a new test is
// not evidence until it has been seen to fail.
//
// How: the filter must pass on this tree. Then a temporary git worktree is made at the base commit (main by default),
// the named test files are copied over it, so the tests are new and the code under test is old, and the filter must
// FAIL there. A pass is the failure: the test cannot tell the fixed code from the broken code. The worktree and its
// folder are removed afterwards whatever happens.
//
// What it can prove: that a regression test over a bug fix is not vacuous. The test must compile against the base, so
// the code it drives must already exist there. For a brand-new surface (a new type, seam or constant) the base has
// nothing to test and the answer is INCONCLUSIVE: prove that test by breaking the guard on this tree, watching the
// test fail, and restoring it. It cannot prove a test is good, only that it is not vacuous against this base; whether
// it asserts the right thing is for review.
const string Usage = """
    usage: prove-new-test --filter <xunit filter> --project <test csproj> --file <test file> [--file ...] [--base <commit>]
           prove-new-test -Filter <filter> -Project <csproj> -TestFiles <file>[,<file>...] [-Base <commit>]
      --filter   the dotnet test filter that selects the new tests, e.g. FullyQualifiedName~The_new_test
      --project  the test project, relative to the repository root
      --file     a file carrying new tests (repeatable), relative to the repository root; carry a new
                 production seam the tests need the same way, or the base will not compile
      --base     the commit the tests must fail against (default: main)
    Exit code: 0 PROVEN (fails at the base, passes here), 1 VACUOUS (passes at the base),
               2 INCONCLUSIVE (a bad argument, fails here, the base does not compile, or no test selected);
               git's own when the worktree cannot be made.
    """;

return await Job.RunAsync("prove-new-test", Usage, args, async () =>
{
    var cli = CommandLine.Parse(ProveNewTest.NormalizeFileArguments(args), ProveNewTest.Options);
    var filter = cli.Value("filter");
    var projectArgument = cli.Value("project");
    if (string.IsNullOrWhiteSpace(filter) || string.IsNullOrWhiteSpace(projectArgument) || cli.Values("file").Count == 0)
    {
        throw new UsageException("--filter, --project and at least one --file are required");
    }

    var baseCommit = cli.Value("base") ?? "main";
    var project = ProveNewTest.RepoRelative(Repo.Root, projectArgument);
    var files = cli.Values("file").Select(file => ProveNewTest.RepoRelative(Repo.Root, file)).Distinct(StringComparer.Ordinal).ToList();
    foreach (var path in files.Prepend(project))
    {
        if (!File.Exists(Repo.PathTo(path)))
        {
            throw new UsageException($"no such file in this tree: {path}");
        }
    }

    // A base that names no commit is a bad argument, found before the slow test run on this tree.
    var resolved = await Command.Of("git", "-C", Repo.Root, "rev-parse", "--verify", "--quiet", baseCommit + "^{commit}").CaptureAsync();
    if (!resolved.Succeeded)
    {
        throw new UsageException($"--base '{baseCommit}' does not name a commit in this repository");
    }

    Interruption.SurviveFirstCtrlC();

    Job.Say($"step 1 of 2: the filter must PASS on this tree ({Repo.Root}).");
    var here = await Command.Of("dotnet", "test", Repo.PathTo(project), "--filter", filter, "--nologo").TeeAsync();
    Interruption.ThrowIfRequested();
    if (ProveNewTest.SelectedNoTest(here.StandardOutput))
    {
        Job.Warn("INCONCLUSIVE - the filter selects no test on this tree. Check its spelling against the test names.");
        return ProveNewTest.Inconclusive;
    }

    if (!here.Succeeded)
    {
        Job.Warn($"INCONCLUSIVE - the filter does not pass on this tree (exit {here.ExitCode}), so a failure at {baseCommit} would prove nothing. Make it pass here first.");
        return ProveNewTest.Inconclusive;
    }

    Job.Say($"step 2 of 2: the filter must FAIL against {baseCommit}. A pass means the test cannot fail.");
    using var workspace = TemporaryFolder.Create("metatron-prove-new-test-");
    var tree = Path.Combine(workspace.Path, "tree");
    var added = await Command.Of("git", "-C", Repo.Root, "worktree", "add", "--detach", tree, baseCommit).CaptureAsync();
    if (!added.Succeeded)
    {
        throw new ScriptFailedException(
            $"could not make a worktree at '{baseCommit}' (git exit {added.ExitCode}): {added.StandardError.Trim()}",
            added.ExitCode);
    }

    try
    {
        foreach (var file in files)
        {
            var target = Path.Combine(tree, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Repo.PathTo(file), target, overwrite: true);
        }

        // The build runs on its own first, so a base that does not compile is told apart from a test that fails.
        var built = await Command.Of("dotnet", "build", Path.Combine(tree, project), "--nologo").RunAsync();
        Interruption.ThrowIfRequested();
        if (built != ExitCodes.Success)
        {
            Job.Warn($"INCONCLUSIVE - {baseCommit} does not compile with these test files (dotnet build exit {built}).");
            Job.Warn("  Carry the production file the tests need (a new seam, a new type) with another --file, or prove");
            Job.Warn("  the test by breaking the guard on this tree instead. A compile error is not the failure this asks for.");
            return ProveNewTest.Inconclusive;
        }

        var atBase = await Command.Of("dotnet", "test", Path.Combine(tree, project), "--no-build", "--filter", filter, "--nologo").TeeAsync();
        Interruption.ThrowIfRequested();
        if (ProveNewTest.SelectedNoTest(atBase.StandardOutput))
        {
            Job.Warn($"INCONCLUSIVE - the filter selects no test at {baseCommit}. Carry every file that holds the new tests with --file.");
            return ProveNewTest.Inconclusive;
        }

        if (atBase.Succeeded)
        {
            Job.Warn($"VACUOUS - the test PASSED against {baseCommit}, the code without the fix, so it cannot fail.");
            Job.Warn("  It asserts something other than the behaviour it names: a constant, a library string, or a state the");
            Job.Warn("  fixture never reaches. Rewrite it to drive the behaviour, then run this again.");
            return ProveNewTest.Vacuous;
        }

        Job.Say($"PROVEN - the test fails against {baseCommit} and passes on this tree.");
        return ProveNewTest.Proven;
    }
    finally
    {
        await RemoveWorktreeAsync(tree);
    }
});

// Unregisters and deletes the temporary worktree. When git cannot, the folder is left to the temporary folder's own
// cleanup and git's record of it is pruned, so no stale worktree entry outlives the run.
static async Task RemoveWorktreeAsync(string tree)
{
    var removed = await Command.Of("git", "-C", Repo.Root, "worktree", "remove", "--force", tree).CaptureAsync();
    if (removed.Succeeded)
    {
        return;
    }

    Job.Warn($"git worktree remove failed (exit {removed.ExitCode}): {removed.StandardError.Trim()}; deleting the folder and pruning instead.");
    try
    {
        Directory.Delete(tree, recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Job.Warn($"could not delete {tree}: {exception.Message}");
    }

    var pruned = await Command.Of("git", "-C", Repo.Root, "worktree", "prune").CaptureAsync();
    if (!pruned.Succeeded)
    {
        Job.Warn($"git worktree prune failed (exit {pruned.ExitCode}): {pruned.StandardError.Trim()}. Run it by hand.");
    }
}
