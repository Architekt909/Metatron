namespace Metatron.Samples.Quickstart;

// The tour's two event kinds, named once and shared by the producer (Program.cs) and the fold
// (BalanceProjection). A published kind is forever: evolve it with a new suffix and an upcaster (ADR-0010),
// never by renaming it.
internal static class DemoKinds
{
    internal const string Deposited = "demo.deposited.v1";

    // The second kind: the fold switches on it to debit.
    internal const string Withdrawn = "demo.withdrawn.v1";
}
