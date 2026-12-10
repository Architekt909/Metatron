namespace Metatron.Scripts;

/// <summary>
/// Reads what git tells a pre-push hook: one line per ref, <c>&lt;local ref&gt; &lt;local sha&gt; &lt;remote ref&gt;
/// &lt;remote sha&gt;</c>, on standard input. A local sha of all zeros means the ref is being deleted on the remote, so
/// no commit is going anywhere.
/// </summary>
public static class PushedRefs
{
    // A SHA-1 name is 40 hex digits and a SHA-256 name is 64; git writes a deletion's local sha as that many zeros.
    private const int ShortestObjectName = 40;

    /// <summary>
    /// True only when every ref in <paramref name="hookInput"/> is a deletion, so the push sends no code and there is
    /// nothing to check. Anything else is false, so the checks run: a ref with a real sha, a line that is not in git's
    /// format, and an empty input (git runs the hook even for a push with nothing to send, and running the checks is
    /// the safe answer to a question that cannot be read).
    /// </summary>
    public static bool OnlyDeletes(string hookInput)
    {
        ArgumentNullException.ThrowIfNull(hookInput);
        var lines = hookInput.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.Count > 0 && lines.TrueForAll(IsDeletion);
    }

    private static bool IsDeletion(string line)
    {
        var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return fields.Length == 4 && fields[1].Length >= ShortestObjectName && fields[1].All(c => c == '0');
    }
}
