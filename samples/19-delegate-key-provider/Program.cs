// Sample 19 — DelegateKeyProvider: bring your own key source (ADR-0031).
//
// Cloud / headless consumers often have no OS keystore (DPAPI / Keychain / Secret Service) but already hold a
// secret — injected from Azure Key Vault, AWS Secrets Manager, an environment variable, a KMS, or an HSM.
// DelegateKeyProvider adapts any `(name, sizeInBytes) => byte[]` function to IKeyProvider, so they supply keys
// without authoring a whole provider class.
//
// The realistic pattern shown here: the deployment injects one master secret (an env var); the resolver derives a
// distinct key per purpose from it with HKDF — deterministic per name (same master => same keys across restarts,
// which the tamper-evident chain and at-rest encryption require) and fail-closed (it throws if the secret is gone).
//
//   run:  dotnet run
using System.Security.Cryptography;
using System.Text;
using Metatron;
using Metatron.Sqlite;

const string EnvVar = "METATRON_SAMPLE19_MASTER_KEY";

// The master secret is 256 bits: the input keying material HKDF-SHA256 derives every per-purpose key from.
const int MasterSecretBytes = 32;

// In production the platform/secret-manager injects this. For a self-contained demo, set it once if absent.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVar)))
    Environment.SetEnvironmentVariable(EnvVar, Convert.ToBase64String(RandomNumberGenerator.GetBytes(MasterSecretBytes)));

#region resolver
// The resolver: read the master secret from the environment and derive a per-name key via HKDF. Fail closed if
// the secret is missing, malformed or too short; never substitute a fallback (that would brick decryption / break the
// chain silently), and name the variable to fix rather than surface a bare parse error.
#region scenario-resolver
static byte[] Resolve(string name, int sizeInBytes)
{
    var base64 = Environment.GetEnvironmentVariable(EnvVar)
        ?? throw new InvalidOperationException(
            $"{EnvVar} is not set: refusing to open the store without key material (fail closed).");
    byte[] master;
    try
    {
        master = Convert.FromBase64String(base64);
    }
    catch (FormatException ex)
    {
        throw new InvalidOperationException(
            $"{EnvVar} is not valid base64: refusing to open the store with malformed key material (fail closed).", ex);
    }

    try
    {
        // HKDF accepts any input length, even zero bytes, so check the length here: base64 of only spaces decodes to
        // nothing, and HKDF would derive keys that anyone can compute.
        if (master.Length < MasterSecretBytes)
            throw new InvalidOperationException(
                $"{EnvVar} decodes to {master.Length} bytes, and it must hold at least {MasterSecretBytes} random bytes: " +
                "refusing to derive keys from a short secret (fail closed).");

        return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, sizeInBytes, salt: null, info: Encoding.UTF8.GetBytes(name));
    }
    finally
    {
        CryptographicOperations.ZeroMemory(master);
    }
}
#endregion
#endregion

var root = Directory.CreateTempSubdirectory("metatron-sample-19-").FullName;
var dbPath = Path.Combine(root, "orders.db");
try
{
    #region provider
    // One DelegateKeyProvider serves both the tamper-evident chain HMAC key and the per-payload AES-GCM key:
    // the store requests each by name, and the resolver derives a distinct key for each from the one master.
    #region scenario-delegate-store
    var keyProvider = new DelegateKeyProvider(Resolve);
    #endregion
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
    {
        DataSource = dbPath,
        Password = "sample-19-page-key",
        Pooling = false,
    });

    using (var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(),
               chainKeyProvider: keyProvider, payloadKeyProvider: keyProvider))
    #endregion
    {
        store.Append(new EventData { StreamId = "orders", Kind = "order.placed.v1", Payload = """{"id":1}""", SchemaVersion = 1 });
        store.Append(new EventData { StreamId = "orders", Kind = "order.shipped.v1", Payload = """{"id":1}""", SchemaVersion = 1 });

        var count = store.ReadFrom(0).Count;
        var valid = store.VerifyIntegrity().IsValid;
        Console.WriteLine($"DelegateKeyProvider (per-purpose keys derived from an env-injected master via HKDF): " +
                          $"{count} events, integrity valid={valid}.");
        if (count != 2 || !valid)
        {
            Console.Error.WriteLine("SAMPLE 19 FAILED: the delegate-keyed store did not round-trip.");
            return 1;
        }
    }

    // Self-verify the fail-closed paths: a secret of only spaces (it decodes to zero bytes) and a 16-byte secret must
    // both be refused before any key is derived.
    var injected = Environment.GetEnvironmentVariable(EnvVar);
    foreach (var (weakSecret, decodedBytes) in new[] { ("   ", 0), (Convert.ToBase64String(new byte[16]), 16) })
    {
        Environment.SetEnvironmentVariable(EnvVar, weakSecret);
        try
        {
            Resolve("metatron-chain", 32);
            Console.Error.WriteLine($"SAMPLE 19 FAILED: a {decodedBytes}-byte master secret was accepted.");
            return 1;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains($"decodes to {decodedBytes} bytes", StringComparison.Ordinal))
        {
            Console.WriteLine($"A {decodedBytes}-byte master secret is refused: {ex.Message}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVar, injected);
        }
    }

    Console.WriteLine("OK: keys came from a caller-supplied function, with no OS keystore and no custom IKeyProvider class.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
