using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Metatron;

/// <summary>
/// The caller-supplied content of a new event. The store stamps <see cref="EventEnvelope.Id"/>,
/// <see cref="EventEnvelope.OccurredAt"/>, and <see cref="EventEnvelope.Sequence"/> on append; the caller
/// owns the opaque <see cref="Kind"/>, <see cref="Payload"/>, stream, and schema version.
/// </summary>
public sealed record EventData
{
    /// <summary>Logical stream the event belongs to.</summary>
    public required string StreamId { get; init; }

    /// <summary>Stable kind discriminator (ADR-0002 compatibility contract).</summary>
    public required string Kind { get; init; }

    /// <summary>Opaque JSON payload.</summary>
    public required string Payload { get; init; }

    /// <summary>Consumer-owned schema version of the payload.</summary>
    public required int SchemaVersion { get; init; }

    // The three fields below are nullable and NOT required (ADR-0011): existing construction sites compile
    // unchanged, and committed NDJSON goldens stay valid (absent ⇒ null). Declared after SchemaVersion so
    // serialized property order extends the established line format instead of reshuffling it.

    /// <summary>
    /// Opaque correlation id: which originating request/run/session this event belongs to (ADR-0011).
    /// Supplied (or not) by the consumer; Metatron never assigns, validates, or interprets it.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Opaque causation id: which prior event directly triggered this one (ADR-0011). Supplied (or not) by
    /// the consumer; Metatron never assigns, validates, or interprets it.
    /// </summary>
    public string? CausationId { get; init; }

    /// <summary>
    /// Optional opaque JSON for consumer-owned envelope-level annotations (ADR-0011). Same opacity
    /// contract as <see cref="Payload"/>: Metatron stores and returns it verbatim, never inspects it.
    /// </summary>
    public string? Metadata { get; init; }

    /// <summary>
    /// Optional consumer-supplied idempotency key (Metatron ADR-0066): a caller-generated id <b>reused</b> across
    /// retries of the same logical append. When set, it is unique within the <see cref="StreamId"/> — a second
    /// append carrying the same (stream, key) is a defined no-op that returns the already-stored event rather
    /// than writing a duplicate row, so a retry into an ambiguous "did my append commit?" failure is write-once
    /// (this is the mechanism that makes ADR-0065's external-store at-least-once safe). The key is matched within
    /// a stream, so the same key in a different stream is a distinct event. Opaque to Metatron — never assigned
    /// or interpreted by it; unlike the tracing ids above it is a write-path dedup control, is NOT echoed on
    /// <see cref="EventEnvelope"/>, and is deliberately NOT part of the tamper-evident chain (its integrity
    /// guarantee is the per-stream unique index). Null disables idempotency for this append (the default; many
    /// null keys never collide). The dedup return semantics are defined on the single-event
    /// <see cref="IEventWriter.Append(EventData)"/> path; a batch append still enforces uniqueness but does not
    /// dedup-skip (see <see cref="IEventWriter.Append(System.Collections.Generic.IReadOnlyList{EventData})"/>).
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Optional key-scope label (Metatron ADR-0103): events carrying a label are encrypted under a data key of the
    /// pair (<see cref="StreamId"/>, label) instead of the stream's own key, so that one pair can be destroyed with
    /// <c>ICompactionMaintenance.ShredKeyScope</c> while the rest of the stream stays readable. Coarser than one event,
    /// finer than a whole stream. <see langword="null"/> is an ordinary event of the stream (the default). The label is
    /// an opaque consumer string: Metatron never interprets it, and it must satisfy <see cref="ValidateKeyScope"/>. A
    /// store that does not encrypt payloads refuses a labelled event: a label with no key to destroy would be a false
    /// promise of erasure.
    /// <para>
    /// The label is stored in plaintext beside the ciphertext, like <see cref="StreamId"/>; keep secrets out of it. It is
    /// not echoed on <see cref="EventEnvelope"/>.
    /// </para>
    /// </summary>
    public string? KeyScope { get; init; }

    /// <summary>
    /// The longest <see cref="KeyScope"/> a store accepts, in characters (which are all ASCII, so also bytes). Long
    /// enough for a generated id or a digest, and short enough to carry on every row and in a keystore name.
    /// </summary>
    public const int MaxKeyScopeLength = 128;

    /// <summary>
    /// Throws if <paramref name="data"/> is not appendable: it is null, its <see cref="StreamId"/> or
    /// <see cref="Kind"/> is empty or whitespace-only, its <see cref="StreamId"/> fails
    /// <see cref="ValidateStreamId"/>, its <see cref="IdempotencyKey"/> is non-null but whitespace-only, or its
    /// <see cref="KeyScope"/> is non-null but fails <see cref="ValidateKeyScope"/>. The <c>required</c> modifier only
    /// guarantees that <see cref="StreamId"/> and <see cref="Kind"/> were *set*, not that they are meaningful: a
    /// <c>required string</c> can still be <c>""</c> or <c>"   "</c>.
    /// <see cref="StreamId"/> is the logical scope every read / stream-version / replay keys off, and
    /// <see cref="Kind"/> is the stable serialization discriminator, so a blank value for either is a consumer
    /// bug that otherwise surfaces only later as undebuggable empty-kind folds or a stream no read can name.
    /// Every writer calls this at the append boundary, so the rejection is one clear, typed exception naming the
    /// offending field, identical across stores. <see cref="Payload"/> and <see cref="Metadata"/> stay fully
    /// opaque (ADR-0001) and are not validated here.
    /// </summary>
    /// <param name="data">The event data about to be appended.</param>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="data"/>'s <see cref="StreamId"/> or
    /// <see cref="Kind"/> is empty or whitespace-only, its <see cref="StreamId"/> fails
    /// <see cref="ValidateStreamId"/>, its <see cref="IdempotencyKey"/> is non-null but whitespace-only, or its
    /// <see cref="KeyScope"/> is non-null but fails <see cref="ValidateKeyScope"/>.</exception>
    public static void ValidateForAppend(EventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // paramName = data (the real method parameter); the message names which field of it is at fault, so
        // the failure is both analyzer-correct and actionable.
        if (string.IsNullOrWhiteSpace(data.StreamId))
            throw new ArgumentException($"{nameof(EventData)}.{nameof(StreamId)} must be a non-empty, non-whitespace value.", nameof(data));
        if (StreamIdProblem(data.StreamId) is { } streamProblem)
            throw new ArgumentException($"{nameof(EventData)}.{nameof(StreamId)} {streamProblem}", nameof(data));
        if (string.IsNullOrWhiteSpace(data.Kind))
            throw new ArgumentException($"{nameof(EventData)}.{nameof(Kind)} must be a non-empty, non-whitespace value.", nameof(data));
        // An idempotency key is optional (null = off), but a blank/whitespace one is a consumer bug: it would
        // silently bucket unrelated retries under the same dedup slot. Reject it the same way as a blank Kind —
        // present-but-meaningless is worse than absent (ADR-0066).
        if (data.IdempotencyKey is not null && string.IsNullOrWhiteSpace(data.IdempotencyKey))
            throw new ArgumentException($"{nameof(EventData)}.{nameof(IdempotencyKey)} must be null or a non-empty, non-whitespace value.", nameof(data));
        // A label names a key that can be destroyed, so a malformed one must never reach the key table or a provider:
        // refuse it here, before any key is minted or any row is written (ADR-0103). null means "no label".
        if (data.KeyScope is { } label && KeyScopeProblem(label) is { } problem)
            throw new ArgumentException($"{nameof(EventData)}.{nameof(KeyScope)} {problem}", nameof(data));
    }

    /// <summary>
    /// Throws if <paramref name="keyScope"/> is not a usable key-scope label (Metatron ADR-0103). A label is 1 to
    /// <see cref="MaxKeyScopeLength"/> characters, each a visible ASCII character (<c>'!'</c> through <c>'~'</c>): no
    /// whitespace, no control character, nothing outside ASCII. ASCII is a deliberate limit, as for project-isolation
    /// scopes (ADR-0081): a label names a key, so it must be the same bytes on every platform and build, with no Unicode
    /// normalization to depend on. Encode any other identity to ASCII yourself (hex, base32url, and so on) before using
    /// it as a label. The same rule guards an append and a shred, so a label that could be written can be named again.
    /// </summary>
    /// <param name="keyScope">The label to check.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyScope"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="keyScope"/> is empty, too long, or holds a character outside
    /// the allowed set.</exception>
    public static void ValidateKeyScope(string keyScope)
    {
        ArgumentNullException.ThrowIfNull(keyScope);
        if (KeyScopeProblem(keyScope) is { } problem)
            throw new ArgumentException($"A key-scope label {problem}", nameof(keyScope));
    }

    /// <summary>
    /// Throws if <paramref name="streamId"/> is empty, holds U+0000 (NUL), or holds a UTF-16 surrogate that is not half
    /// of a well-formed pair. Any other string passes, a whitespace-only one included. The message names the offending
    /// code unit and its index. The exception's parameter name is the caller's argument expression, so an id passed as
    /// a literal appears in the exception as that literal's source text.
    /// </summary>
    /// <param name="streamId">The stream id to check.</param>
    /// <param name="paramName">The name the exception gives the argument; the compiler fills in the caller's argument
    /// expression.</param>
    /// <exception cref="ArgumentNullException"><paramref name="streamId"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="streamId"/> is empty, holds U+0000, or holds an unpaired
    /// surrogate.</exception>
    public static void ValidateStreamId(
        string streamId, [CallerArgumentExpression(nameof(streamId))] string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(streamId, paramName);
        if (StreamIdProblem(streamId) is { } problem)
            throw new ArgumentException($"A stream id {problem}", paramName);
    }

    // Why a label is unusable, or null when it is fine. Shared by the append-boundary and the shred validators so they can
    // never disagree about what a label is.
    private static string? KeyScopeProblem(string label)
    {
        if (label.Length == 0)
            return "must not be empty.";
        if (label.Length > MaxKeyScopeLength)
            return $"must be at most {MaxKeyScopeLength} characters; this one is {label.Length}.";
        foreach (var ch in label)
        {
            // Visible ASCII only: rejecting everything else also rejects whitespace, NUL, every control character, and
            // any unpaired UTF-16 surrogate, so no two distinct labels can ever collapse to the same stored bytes.
            if (ch is < '!' or > '~')
                return "must be visible ASCII only ('!' through '~'), with no whitespace or control characters; "
                    + "encode any other identity to ASCII first.";
        }

        return null;
    }

    // Why a string fails the stream-id rule, or null when it passes. It does not judge whitespace. A vectorised search
    // finds the NUL and each surrogate; the framework's decoder judges each surrogate it finds, and any status but Done
    // is an unpaired one (a high surrogate at the end is NeedMoreData, not InvalidData). The surrogate search stops at
    // the NUL, so the fault reported is the first. .NET 10 has no Utf16.IsValid. O(n); a string that passes allocates
    // nothing.
    private static string? StreamIdProblem(string streamId)
    {
        const char Nul = '\0';
        if (streamId.Length == 0)
            return "must not be empty.";

        var id = streamId.AsSpan();
        var fault = id.IndexOf(Nul);
        var searched = fault < 0 ? id : id[..fault];
        var at = 0;
        while (searched[at..].IndexOfAnyInRange('\uD800', '\uDFFF') is var next and >= 0)
        {
            at += next;
            if (Rune.DecodeFromUtf16(searched[at..], out _, out var consumed) != OperationStatus.Done)
            {
                fault = at;
                break;
            }

            at += consumed;
        }

        if (fault < 0)
            return null;

        var unit = (int)id[fault];
        return FormattableString.Invariant(
            $"must not hold U+{(int)Nul:X4} or an unpaired UTF-16 surrogate; it holds U+{unit:X4} at index {fault}.");
    }
}
