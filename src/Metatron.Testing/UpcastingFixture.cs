using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Metatron.Serialization;

namespace Metatron.Testing;

/// <summary>
/// One committed fixture case for event-shape evolution (Metatron ADR-0010): a historical payload exactly
/// as it was written (kind + raw JSON) and the current-shape event it must deserialize to through the
/// registered upcaster chain.
/// </summary>
public sealed record UpcastExpectation
{
    /// <summary>The stable kind string the payload was stored under (a retired kind for old shapes).</summary>
    public required string Kind { get; init; }

    /// <summary>The historical payload JSON, byte-for-byte as committed in the fixture corpus.</summary>
    public required string PayloadJson { get; init; }

    /// <summary>
    /// The current-shape event the chain must produce. Compared via <see cref="object.Equals(object)"/> —
    /// consumer event records get the required value equality for free.
    /// </summary>
    public required IEvent Expected { get; init; }
}

/// <summary>
/// The regression net for event evolution (Metatron ADR-0010): asserts that a committed corpus of
/// old-shape payloads still deserializes through the upcaster chain to the expected current shapes.
/// Framework-agnostic — failures throw one exception carrying a per-case report, so the helper plugs into
/// any test runner without an assertion-library dependency.
/// </summary>
public static class UpcastingFixture
{
    /// <summary>
    /// Runs every case in <paramref name="corpus"/> through <paramref name="serializer"/> and throws a
    /// single aggregated <see cref="InvalidOperationException"/> describing every failing case, so one run reports
    /// the whole damage instead of stopping at the first regression. A case fails when it deserializes to the wrong
    /// type or value, or when deserializing it throws (a payload that no longer fits its type, or an upcaster that
    /// returned null); a throwing case is reported with its exception and the run goes on to the next case.
    /// </summary>
    /// <remarks>
    /// Reflective by nature: it drives the open <see cref="IEventSerializer.DeserializePayload"/> seam over
    /// consumer payload types (ADR-0001), so it forwards the same trim/AOT annotation rather than hiding it.
    /// A trimmed/AOT consumer runs its upcast corpus with a serializer backed by its source-generated context.
    /// </remarks>
    [RequiresUnreferencedCode(IEventSerializer.ReflectivePayloadJson)]
    [RequiresDynamicCode(IEventSerializer.ReflectivePayloadJson)]
    public static void AssertAll(IEventSerializer serializer, IEnumerable<UpcastExpectation> corpus)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(corpus);

        List<string> failures = [];
        var index = 0;
        foreach (var expectation in corpus)
        {
            IEvent actual;
            try
            {
                actual = serializer.DeserializePayload(expectation.Kind, expectation.PayloadJson);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                // The failures a changed shape or a broken chain produce; anything else is a defect in the
                // fixture's inputs and propagates.
                failures.Add($"[{index}] kind '{expectation.Kind}': expected {Describe(expectation.Expected)} but deserializing threw {ex.GetType().Name}: {ex.Message}");
                index++;
                continue;
            }

            if (!Equals(actual, expectation.Expected))
                failures.Add($"[{index}] kind '{expectation.Kind}': expected {Describe(expectation.Expected)} but got {Describe(actual)}.");
            index++;
        }

        if (failures.Count > 0)
            throw new InvalidOperationException($"Upcast fixture corpus failed ({failures.Count} of {index} cases):\n{string.Join('\n', failures)}");
    }

    private static string Describe(IEvent @event) => $"{@event.GetType().Name} {@event}";
}
