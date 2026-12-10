using System.Security.Cryptography;
using Metatron.Sqlite;

namespace MetatronGameKit.Composition;

/*
  HeadlessKeystore — a revocable key store that lives only in memory, for runs that must not touch the machine's
  OS keystore: a game's selfcheck, and the tests. It is the library's DelegateKeyProvider (the same seam a real
  KMS-backed provider would use) over a dictionary:
    * a key is minted once at random and cached, so the same instance returns the same key for a name across a
      store's open and reopen, as a persistent keystore does — share one instance for a run's whole lifetime;
    * RevokeKey removes it, so a later request mints a fresh, unrelated key: the revocation contract that a shred
      and the Rite of Revocation depend on.

  Metatron.Testing's InMemoryKeyProvider cannot stand in, because it cannot revoke a key. The dictionary is not
  synchronized: the selfcheck runs its seeds one after another, and each test builds its own instance.
*/
internal static class HeadlessKeystore
{
    internal static DelegateKeyProvider Revocable()
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        return new DelegateKeyProvider(
            (name, size) =>
            {
                if (!keys.TryGetValue(name, out var key))
                {
                    key = RandomNumberGenerator.GetBytes(size);
                    keys[name] = key;
                }

                return key;
            },
            destroy: name => keys.Remove(name));
    }
}
