using System.Globalization;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// `metatron verify`: structural and cryptographic integrity (ADR-0017, ADR-0025, ADR-0039), or with --head the
// O(1) head-only check (ADR-0052). Every integrity failure exits 3, and with a chain key given so does every chain or
// anchor mismatch; only a chain that appears keyed, checked with no key at all, exits 9 (ADR-0095).
internal static class VerifyVerb
{
    public static int Run(SqliteConnection connection, CliOptions options, TextWriter stdout, TextWriter stderr)
    {
        // --head: O(1) head-only check (ADR-0052). Reads the committed anchor and the actual head under a
        // single pinned WAL snapshot — catches tail-truncation and head-regression without walking the chain.
        // Honest boundary stated in the help text: a content rewrite below the last verified watermark is not
        // caught by this check; use a full verify (without --head) as the periodic backstop.
        if (options.Has("head"))
            return VerifyHead(connection, options.ResolveChainKey(), stdout, stderr);

        // Resolved up front so the empty-log check below can consult the head anchor. The key comes from an env
        // var named on the command line, never from the command line itself.
        var chainKey = options.ResolveChainKey();

        // Every count, row, link and anchor verify compares or weighs is read in one deferred read snapshot of the log.
        // A writer that commits while verify runs (an append, a truncation) then cannot make two reads disagree: an
        // event count read before the commit and a distinct-id count read after it would report duplicate ids on a
        // healthy log. Every helper below reads in this snapshot and begins none of its own. SQLite's page check
        // (quick_check) runs after the snapshot ends and takes its own read lock.
        long count, lowest, highest;
        long distinctIds = 0;
        List<string> rowProblems = [];
        IntegrityVerifier.ChainWalk walk = default;
        IntegrityVerifier.AnchorCheck anchor;
        var chainAbsent = false;
        var strippedUnderKey = false;
        var anchorWeighed = false;
        var keyFit = ChainKeyFit.Fits;
        using (var snapshot = connection.BeginTransaction(deferred: true))
        {
            (count, lowest, highest) = EventReader.Counts(connection);

            // An empty events table is "vacuously OK" only if no head anchor remembers a non-zero head; it is weighed
            // below.
            anchor = IntegrityVerifier.VerifyHeadAnchor(connection, snapshot, chainKey);
            if (count > 0)
            {
                // One integer: how many distinct ids the events table holds. Ids are unique per event, so fewer distinct
                // ids than rows means a duplicated id.
                distinctIds = EventReader.ScalarLong(connection, "SELECT COUNT(DISTINCT id) FROM events;");

                // Row readability: map every row exactly as inspect and export read it, so a value the store never writes
                // (a NULL, an out-of-range schema_version, an occurred_at that is not a timestamp, an unknown codec, a
                // payload that does not decode) is a problem at its sequence in any row, including the pre-chain rows the
                // chain walk skips and every row of a log with no chain at all.
                rowProblems = EventReader.CheckRows(connection);

                // The cryptographic walk (ADR-0017): recompute every chain hash from raw stored bytes. A keyed chain needs
                // the writer's key, supplied hex-encoded via an env var. The head anchor (ADR-0025) is a committed record
                // of the true head, so a truncated tail (a shorter but internally consistent chain the walk cannot catch)
                // is exposed.
                walk = IntegrityVerifier.VerifyChain(connection, snapshot, chainKey);

                // "Chain absent" = a non-empty log with no row carrying a chain hash. This catches both shapes of an
                // unprotected log: a pre-0.14 schema with no chain_hash column (HasChain == false), and a modern schema
                // whose chain_hash was wiped to NULL on every row. Either way the tamper-evidence layer is missing, so the
                // chain cannot vouch for completeness or authenticity.
                chainAbsent = !walk.HashedRows;

                // With a chain key given, a log whose rows carry no chain is weighed by its head anchor. An anchor table
                // whose anchor fails (it does not recompute under the key, it names another head, or its row is gone from
                // a non-empty log) means the chain was stripped from a log that had one, or the key is not the writer's.
                // That is a failed check: the chain-absent verdict would send the key holder to --allow-legacy, which
                // passes the forgery (ADR-0095). With a key, the walk also fails at the first row with no chain hash, so
                // the chain-absent verdict below stands only without a key, or for a schema with no chain column.
                strippedUnderKey = chainAbsent && chainKey is not null && anchor.Failure is not null;
                anchorWeighed = !chainAbsent || strippedUnderKey;

                // A recomputed hash that disagrees with the stored one proves damage only under the writer's key. A row
                // the walk verified already shows the key fits; with none verified, the rest of the chain and the anchor
                // weigh it. Only a chain that appears keyed, checked with no key, is left unchecked: with a key given
                // every mismatch stands as a failure, because a forger without the key can make a changed log look like
                // a key that does not fit (ADR-0095). A log with no chain is otherwise answered by the chain-absent
                // verdict below, whatever key was given.
                if (anchorWeighed && walk.Chained == 0 && (walk.FailureDependsOnKey || anchor.FailureDependsOnKey))
                    keyFit = ChainKeyEvidence.Assess(connection, snapshot, chainKey);
            }
        }

        var pageDamage = PageDamage(connection);
        var problems = new List<string>();
        if (count == 0)
        {
            // An anchor recording head_sequence > 0 over an emptied table is total truncation to zero (every event
            // deleted, the worst possible loss) and must fail closed, not read as a clean empty log. VerifyHeadAnchor
            // exposes it via its sequence-drift check (recorded head N, found 0) even without the chain key; a genuinely
            // fresh log has no anchor row (or one recording 0) and passes cleanly. Reported here regardless of chain
            // presence: an emptied log has no chain by definition, but the anchor is precisely the proof that rows once
            // existed.
            if (pageDamage is not null)
                problems.Add(pageDamage);
            if (anchor.Failure is not null)
                problems.Add(anchor.Failure);
            if (problems.Count > 0)
            {
                foreach (var problem in problems)
                    stderr.WriteLine($"verify: FAIL: {problem}");
                return ExitCode.VerifyProblems;
            }

            stdout.WriteLine("verify: empty log, OK.");
            return ExitCode.Ok;
        }

        // Retained-range contiguity is a pre-chain heuristic: truncation (ADR-0007) only ever removes a prefix,
        // so a hole inside lowest..highest could mean lost rows. But an AUTOINCREMENT value is also skipped by a
        // perfectly normal rolled-back transaction, leaving a benign gap (e.g. 1,2,4) with no lost row. The hash
        // chain is a strictly stronger row-completeness proof — deleting a real middle row breaks the successor's
        // chain link — so this gap is only reported as a problem when no chain is present to prove completeness
        // (ADR-0039); with a validated chain present, a gap is treated as a benign rollback skip.
        var hasGap = highest - lowest + 1 != count;
        var gapDetail = hasGap
            ? $"sequence gap inside retained range {lowest}..{highest}: expected {highest - lowest + 1} events, found {count}."
            : null;

        if (distinctIds != count)
            problems.Add($"duplicate event ids: {count} events but only {distinctIds} distinct ids.");
        problems.AddRange(rowProblems);
        if (pageDamage is not null)
            problems.Add(pageDamage);

        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"events {count:N0}, retained range {lowest}..{highest}"));
        var allowLegacy = options.Has("allow-legacy");
        var chainUnchecked = keyFit == ChainKeyFit.KeyNeeded;
        var chainFailure = chainUnchecked && walk.FailureDependsOnKey ? null : walk.Failure;
        var anchorFailure = chainUnchecked && anchor.FailureDependsOnKey ? null : anchor.Failure;

        // A retained-range gap is corruption only when no chain proves completeness (ADR-0039). With chained rows
        // present, the chain (pass or fail, below) is the authority on a lost row; the contiguity heuristic can
        // only false-positive on a benign rollback skip there, so it is suppressed.
        if (hasGap && chainAbsent)
            problems.Add(gapDetail!);

        stdout.WriteLine(ChainStatus(walk, keyFit, chainKey, strippedUnderKey));
        // A damaged row fails both the row check above and the walk, with the same line; list it once.
        if (walk.HasChain && chainFailure is not null && !problems.Contains(chainFailure, StringComparer.Ordinal))
            problems.Add(chainFailure);

        // The head anchor only means something when a chain exists to anchor. With no chain at all (chainAbsent), the
        // "cannot verify" verdict below is the answer — a missing anchor row there is part of the same stripped-protection
        // picture and must not pre-empt the distinct chain-absent code with a generic problem. So report the anchor
        // (present/not-present, or a fail-closed problem: a mismatched anchor, or no anchor over a non-empty chained
        // log) only for a chained log. Only a not-applicable anchor (no anchor table under a head row with no chain
        // hash) prints a clean status. A chain stripped from a log checked with its key is the exception: there the
        // anchor is the evidence, and its failure is reported.
        if (anchorWeighed)
        {
            if (anchorFailure is not null)
                problems.Add(anchorFailure);
            else if (chainUnchecked && anchor.HasAnchor)
                stdout.WriteLine("head anchor: present, not verified (see the chain key below).");
            else
                stdout.WriteLine(anchor.HasAnchor
                    ? "head anchor: present (tail-truncation protected)."
                    : "head anchor: not present (no anchor table, and the head row carries no chain hash: tail-truncation protection not applicable).");
        }

        // Concrete structural/chain defects (a hole, a duplicate id, a chain mismatch, a broken anchor) are the
        // most actionable failure, so they win the exit code even on a chain-less log or a keyed chain checked without
        // its key.
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
                stderr.WriteLine($"verify: FAIL: {problem}");
            if (chainUnchecked)
                stderr.WriteLine($"verify: the hash chain was not checked: {ChainKeyEvidence.Explain(keyFit)}.");
            else if (keyFit == ChainKeyFit.KeyUnproved)
                stderr.WriteLine($"verify: {ChainKeyEvidence.Explain(keyFit)}.");

            // The first sequence where the chain or the head anchor stops matching, as the store's VerifyIntegrity
            // reports it in IntegrityReport.FirstDivergenceSequence: the chain walk runs first, so its row wins. The
            // anchor counts only where it was reported above.
            var firstDivergence = chainFailure is not null ? walk.FirstDivergence
                : !anchorWeighed || anchorFailure is null ? null
                : anchor.FirstDivergence;
            if (firstDivergence is not null)
                stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"verify: first divergence at sequence {firstDivergence}"));
            return ExitCode.VerifyProblems;
        }

        // A chain that appears keyed, checked with no key, cannot be checked at all: nothing was found wrong, and nothing
        // could be. It is neither OK nor an integrity failure (ADR-0039's taxonomy, code 9).
        if (chainUnchecked)
        {
            stderr.WriteLine($"verify: CANNOT VERIFY: {ChainKeyEvidence.Explain(keyFit)}.");
            return ExitCode.ChainKeyNeeded;
        }

        // A log with no tamper-evident chain has its entire cryptographic protection layer missing — there is
        // nothing to verify, so reporting "OK" would read "all safe" when really there is no alarm system
        // installed. Fail with a distinct "cannot verify" code (ADR-0039) unless the operator explicitly opts in
        // to inspecting a legacy log, in which case it is a printed caveat, not a failure.
        if (chainAbsent)
        {
            if (!allowLegacy)
            {
                stderr.WriteLine(
                    "verify: CANNOT VERIFY: this database has no tamper-evident hash chain (a log written before Metatron "
                    + "0.14, or one whose chain was stripped). Its integrity cannot be cryptographically checked. Pass "
                    + "--allow-legacy to inspect it anyway (the structural checks above still ran).");
                return ExitCode.ChainAbsent;
            }

            stdout.WriteLine(
                "verify: OK (structural), but this log has NO tamper-evident hash chain, so its integrity is NOT "
                + "cryptographically verified (--allow-legacy). Re-key it through a current writer to gain a chain.");
            return ExitCode.Ok;
        }

        // "OK" on an unkeyed chain must not read as protection from someone with write access: an unkeyed SHA-256
        // chain catches corruption and any edit made without recomputing the chain, but anyone who can edit rows
        // can recompute it. A keyed chain moves that line to "anyone without the key".
        if (chainKey is null)
            stdout.WriteLine(
                "verify: OK, but the chain is UNKEYED (SHA-256): it detects corruption and any edit made without "
                + "recomputing the chain, NOT an edit by someone who recomputes it. Use a keyed chain and pass "
                + "--chain-key-env to detect edits by anyone without the key.");
        else
            stdout.WriteLine("verify: OK.");
        return ExitCode.Ok;
    }

    // SQLite's own check of the pages of every table and index. PRAGMA quick_check(1) returns one row: "ok", or its
    // first finding (the argument caps the findings at one) after a heading line "*** in database main ***". A page that
    // cannot be read is such a finding, in a plaintext and an encrypted file alike.
    private static string? PageDamage(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(1);";
        var answer = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
        if (string.Equals(answer, "ok", StringComparison.Ordinal))
            return null;

        var finding = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("***", StringComparison.Ordinal));
        return $"SQLite's page check found damage ({string.Join(' ', finding)}). Restore the file from a backup or a replica.";
    }

    // The one-line summary of the chain walk.
    private static string ChainStatus(IntegrityVerifier.ChainWalk walk, ChainKeyFit keyFit, byte[]? chainKey, bool strippedUnderKey)
    {
        // No row carries a chain hash, and the head anchor fails under the given key: the log is not simply older than
        // the chain, so the line says only what is known and leaves the verdict to the anchor's failure below.
        if (strippedUnderKey)
            return "hash chain: not present on any row, and the head anchor does not vouch for that under this key (see below).";

        if (!walk.HasChain)
            return "hash chain: not present (a log written before Metatron 0.14).";

        if (keyFit == ChainKeyFit.KeyNeeded)
            return "hash chain: keyed (HMAC-SHA256), not verified: no --chain-key-env was given.";

        // A walk that failed counts only the rows it verified before the first bad one, so the count is labelled as
        // such: a bare "0 chained row(s)" on a chain that failed at its first row reads as "no chain at all".
        var verifiedRows = walk.Failure is null
            ? string.Create(CultureInfo.InvariantCulture, $"{walk.Chained:N0} chained row(s)")
            : string.Create(CultureInfo.InvariantCulture, $"{walk.Chained:N0} row(s) verified before the first mismatch");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"hash chain: {verifiedRows}, {walk.PreChain:N0} pre-chain row(s), {(chainKey is null ? "unkeyed (SHA-256)" : "keyed (HMAC-SHA256)")} verification");
    }

    // O(1) head-only integrity check (ADR-0052): reads the committed head anchor via raw SQL, replicating the
    // adapter's own VerifyHead read. Exit 3 on any integrity failure — the same code as a full-verify failure — and, as
    // in a full verify, on any anchor mismatch when a chain key was given; 9 only when the chain appears keyed and no
    // key was given.
    private static int VerifyHead(SqliteConnection connection, byte[]? chainKey, TextWriter stdout, TextWriter stderr)
    {
        IntegrityVerifier.HeadCheck result;
        ChainKeyFit keyFit;

        // The head check and the key evidence that weighs it read one deferred read snapshot, so an append committing
        // between them cannot weigh one head against the links of another.
        using (var snapshot = connection.BeginTransaction(deferred: true))
        {
            result = IntegrityVerifier.VerifyHeadOnly(connection, snapshot, chainKey);

            // An anchor MAC that disagrees with a head whose sequence it names proves a rewrite only under the writer's
            // key; the newest links weigh the key in O(1), exactly as a full verify weighs the whole chain.
            keyFit = result.FailureDependsOnKey
                ? ChainKeyEvidence.Assess(connection, snapshot, chainKey, ChainKeyEvidence.HeadCheckLinks)
                : ChainKeyFit.Fits;
        }
        if (keyFit == ChainKeyFit.KeyNeeded)
        {
            stdout.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"verify --head (O(1)): head sequence {result.HeadSequence}, status: not verified (the chain appears keyed, and no chain key was given)"));
            stderr.WriteLine($"verify --head: CANNOT VERIFY: {ChainKeyEvidence.Explain(keyFit)}.");
            return ExitCode.ChainKeyNeeded;
        }

        // A missing anchor is labelled by whether the anchor table exists.
        var statusLabel = result.Status switch
        {
            HeadIntegrityStatus.Intact => "intact",
            HeadIntegrityStatus.Empty => "empty (vacuously intact)",
            HeadIntegrityStatus.TailTruncated => "FAIL: tail truncated",
            HeadIntegrityStatus.AnchorMismatch => "FAIL: the head anchor does not match the head",
            HeadIntegrityStatus.NoAnchor when result.PredatesAnchor => "FAIL: no head anchor: the log has no anchor table",
            HeadIntegrityStatus.NoAnchor => "FAIL: no head anchor on a non-empty log",
            _ => "FAIL: unknown status",
        };

        stdout.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"verify --head (O(1)): head sequence {result.HeadSequence}, status: {statusLabel}"));

        if (!result.IsIntact)
        {
            if (result.Failure is not null)
                stderr.WriteLine($"verify --head: FAIL: {result.Failure}");
            if (keyFit == ChainKeyFit.KeyUnproved)
                stderr.WriteLine($"verify --head: {ChainKeyEvidence.Explain(keyFit)}.");
            return ExitCode.VerifyProblems;
        }

        // As in a full verify, a pass on an unkeyed anchor must not read as protection from someone with write access:
        // anyone who can edit rows can recompute an unkeyed anchor and the links under it.
        if (chainKey is null && result.Status == HeadIntegrityStatus.Intact)
        {
            stdout.WriteLine(
                "verify --head: OK, but the chain is UNKEYED (SHA-256): its head anchor detects corruption and a cut-off "
                + "tail, NOT an edit by someone who recomputes it. Use a keyed chain and pass --chain-key-env to detect "
                + "a rewritten head by anyone without the key. The head check reads no event's contents: run a full "
                + "verify for those.");
        }
        else
        {
            stdout.WriteLine("verify --head: OK.");
        }

        return ExitCode.Ok;
    }
}
