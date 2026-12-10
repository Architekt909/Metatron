using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Metatron.Tests;

/// <summary>
/// The gate against a document citing a test that does not exist. The claim matrix, the specs and the playtest
/// criteria prove a claim by naming the test that proves it — <c>`SnapshotBootTests.Capture_round_trips_and_is_byte_stable`</c>,
/// <c>`AsyncEventReadsTests.cs`</c> — and a rename or a deletion in <c>tests/</c> would otherwise leave that claim
/// resting on nothing without any build noticing.
///
/// <para><b>What it checks.</b> Every backticked citation of a type whose name ends in <c>Tests</c>, in the living
/// documents: <c>`XTests.cs`</c> must be a file under <c>tests/</c>, <c>`XTests`</c> must be a declared type, and
/// <c>`XTests.Member`</c> must be a member (method, field, constant, property or nested type) declared in a file that
/// declares <c>XTests</c>. A test that is planned but not yet written is cited by its bare name, without the class,
/// which this gate does not read.</para>
///
/// <para><b>What it skips, and why.</b> The history: the ADRs (immutable, so they keep the names of their day), the
/// chronicles, the CHANGELOG, and the implementation plans and their audit findings, which record what a test WAS
/// called when a row was written. The playtest criteria under <c>docs/plans/playtest-program/specs</c> are not history:
/// the claim matrix cites them as live evidence, so they are checked.</para>
///
/// <para><b>Why a test and not a script.</b> The same reason as <see cref="ReleaseChangelogTests"/>: it runs in both
/// gates with no new wiring, and a rename is a change to this test project, so the commit that renames a test runs
/// this check. It refuses to pass having read no citation.</para>
/// </summary>
public sealed class DocumentationCitationTests
{
    // A backticked citation: `XTests`, `XTests.cs` or `XTests.Member`. The class must end in "Tests" so prose such
    // as `ReplayOracle.VerifyTrace` (a library API, not a test) is not read as a citation.
    private static readonly Regex Citation = new(
        @"`(?<type>[A-Z]\w*Tests)(?:\.(?<member>\w+))?`",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    // A type declaration in a test file: "class X", "sealed class X(", "record X", "struct X".
    private static readonly Regex TypeDeclaration = new(
        @"\b(?:class|record|struct|interface|enum)\s+(?<name>\w+)",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    [Fact]
    public void Every_test_a_living_document_cites_exists()
    {
        var root = RepoRoot();
        var testSources = TestSources(root);
        var testFileNames = testSources.Keys.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);

        // Type name -> the text of every file that declares it (a partial class may span several files).
        var declaringText = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (_, text) in testSources)
        {
            foreach (Match declaration in TypeDeclaration.Matches(text))
            {
                var name = declaration.Groups["name"].Value;
                if (!declaringText.TryGetValue(name, out var texts))
                {
                    declaringText[name] = texts = [];
                }

                texts.Add(text);
            }
        }

        var checkedCitations = 0;
        var dangling = new List<string>();
        foreach (var document in LivingDocuments(root))
        {
            var lines = File.ReadAllLines(document);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match citation in Citation.Matches(lines[i]))
                {
                    checkedCitations++;
                    var type = citation.Groups["type"].Value;
                    var member = citation.Groups["member"];
                    var resolves = member.Success switch
                    {
                        true when member.Value == "cs" => testFileNames.Contains(type + ".cs"),
                        true => declaringText.TryGetValue(type, out var texts) && texts.Exists(t => DeclaresMember(t, member.Value)),
                        false => declaringText.ContainsKey(type),
                    };

                    if (!resolves)
                    {
                        dangling.Add($"{Path.GetRelativePath(root, document)}:{i + 1}: {citation.Value}");
                    }
                }
            }
        }

        checkedCitations.Should().BePositive("the living documents cite tests; reading none means the scan looked in the wrong place");
        dangling.Should().BeEmpty(
            "a document that proves a claim by naming a test must name one that exists; rename the citation with the test, " +
            "or cite a planned test by its bare name without the class");
    }

    // A member declaration: the name followed by a parameter list, a type-parameter list, an initialiser, a property
    // body or the end of a field — or a nested type of that name.
    private static bool DeclaresMember(string text, string member) =>
        Regex.IsMatch(
            text,
            $@"\b{Regex.Escape(member)}\s*[(<={{;]|\b(?:class|record|struct|enum)\s+{Regex.Escape(member)}\b",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));

    // Every .cs file under tests/, keyed by path; build output is not source.
    private static Dictionary<string, string> TestSources(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .ToDictionary(path => path, File.ReadAllText, StringComparer.Ordinal);

    private static bool IsBuildOutput(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Contains("bin", StringComparer.Ordinal) || segments.Contains("obj", StringComparer.Ordinal);
    }

    // The documents that state what is true now. See the class summary for what is skipped and why.
    private static IEnumerable<string> LivingDocuments(string root)
    {
        var docs = Path.Combine(root, "docs");
        var playtestCriteria = Path.Combine(docs, "plans", "playtest-program", "specs") + Path.DirectorySeparatorChar;
        bool IsHistory(string path) =>
            path.StartsWith(Path.Combine(docs, "adr") + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || string.Equals(path, Path.Combine(docs, "chronicles.md"), StringComparison.Ordinal)
            || (path.StartsWith(Path.Combine(docs, "plans") + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.StartsWith(playtestCriteria, StringComparison.Ordinal));

        return Directory.EnumerateFiles(docs, "*.md", SearchOption.AllDirectories)
            .Where(path => !IsHistory(path))
            .Append(Path.Combine(root, "README.md"));
    }

    /// <summary>The repository root, from this file's compile-time path (see <see cref="ReleaseChangelogTests"/>).</summary>
    private static string RepoRoot([CallerFilePath] string callerFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(callerFile)!, "..", ".."));
}
