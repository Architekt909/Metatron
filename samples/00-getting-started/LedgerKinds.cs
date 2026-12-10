namespace Metatron.Samples.GettingStarted;

#region kinds
// The ledger's event kinds, written once and shared by the code that appends and the projection that folds. A kind
// is stored with every event, so it never changes: a new payload shape gets a new kind with the next suffix.
internal static class LedgerKinds
{
    internal const string Deposited = "ledger.deposited.v1";
    internal const string Withdrawn = "ledger.withdrawn.v1";
}
#endregion
