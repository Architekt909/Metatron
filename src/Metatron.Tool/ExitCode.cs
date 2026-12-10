namespace Metatron.Tool;

// Distinct, documented process exit codes (ADR-0039) — kept here, not as bare literals, so the usage legend, the
// throw sites, and any future caller stay in lockstep. A script branches on why a run failed (missing file vs.
// needs-a-key vs. foreign file vs. no chain), not just "non-zero".
internal static class ExitCode
{
    public const int Ok = 0;
    public const int UsageError = 1;
    public const int Failure = 2;
    public const int VerifyProblems = 3;
    public const int DatabaseNotFound = 4;
    public const int CannotDecrypt = 5;   // encrypted + key missing/wrong
    public const int NotADatabase = 6;    // foreign / corrupt file
    public const int ChainAbsent = 7;     // verify cannot run: no hash chain (ADR-0039)
    public const int Corrupt = 8;         // a valid DB whose stored page is malformed (SQLITE_CORRUPT) — distinct from a foreign/wrong-key file (NotADatabase)
    public const int ChainKeyNeeded = 9;  // verify cannot run: the chain appears keyed and no chain key was given (ADR-0095)
}
