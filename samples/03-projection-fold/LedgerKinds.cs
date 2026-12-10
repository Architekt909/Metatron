namespace Metatron.Samples.ProjectionFold;

// The ledger's event kinds, named once and shared by the producer (Program.cs) and the fold
// (BalanceProjection). A published kind is a forever contract, so it is written in one place, never retyped.
internal static class LedgerKinds
{
    internal const string Deposited = "ledger.deposited.v1";
    internal const string Withdrawn = "ledger.withdrawn.v1";
}
