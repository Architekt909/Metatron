using Metatron.Serialization;

namespace Metatron.Tests;

/// <summary>
/// The kind↔type registry's registration guards (Metatron ADR-0002/ADR-0010): a published kind maps to
/// exactly one type and vice-versa; identical re-registration is idempotent; empty kinds and null upcasters
/// are rejected; the cycle guard rejects ONLY true cycles, never a valid chain extension; and
/// <see cref="EventKindRegistry.Validate"/> passes a complete chain and names the exact dead end and fix of a broken
/// one. Upcast READ behavior lives in <see cref="UpcastingTests"/>, and the frozen serializer in
/// <see cref="EventKindRegistryFreezeTests"/>; this file pins the registration surface.
/// </summary>
public sealed class EventKindRegistryTests
{
    private sealed record Alpha(int N) : IEvent;
    private sealed record Beta(int N) : IEvent;

    // A 4-link evolution chain for the cycle-guard tests (registered as upcasters only; the cycle walk
    // consults the upcaster graph, not the kind map).
    private sealed record V0(string Text) : IEvent;
    private sealed record V1(string Text) : IEvent;
    private sealed record V2(string Text) : IEvent;
    private sealed record V3(string Text) : IEvent;

    [Fact]
    public void Registering_a_second_type_under_an_existing_kind_throws_naming_the_kind()
    {
        var act = () => new EventKindRegistry()
            .Register<Alpha>("dup.kind.v1")
            .Register<Beta>("dup.kind.v1");

        // Names the conflicting kind so the message is actionable (guards the message string, not just the throw).
        act.Should().Throw<ArgumentException>().WithMessage("*dup.kind.v1*").And.Message.Should().Contain("already registered");
    }

    [Fact]
    public void Registering_a_type_under_a_second_kind_throws_naming_the_first_kind()
    {
        // The reverse-map conflict branch — a type can carry only ONE kind.
        var act = () => new EventKindRegistry()
            .Register<Alpha>("alpha.first.v1")
            .Register<Alpha>("alpha.second.v1");

        act.Should().Throw<ArgumentException>().WithMessage("*alpha.first.v1*").And.Message.Should().Contain("already registered");
    }

    [Fact]
    public void Re_registering_the_identical_kind_and_type_is_idempotent()
    {
        // Both conflict guards must treat "same kind, same type" as a no-op, not a conflict.
        var act = () => new EventKindRegistry()
            .Register<Alpha>("same.v1")
            .Register<Alpha>("same.v1");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Register_rejects_a_null_or_empty_kind(string? kind)
    {
        var act = () => new EventKindRegistry().Register<Alpha>(kind!);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void RegisterRevision_rejects_a_null_or_empty_kind(string? kind)
    {
        var act = () => new EventKindRegistry().RegisterRevision<Alpha>(kind!);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void RegisterUpcaster_rejects_a_null_converter()
    {
        var act = () => new EventKindRegistry().RegisterUpcaster<V1, V2>(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void A_valid_chain_extension_passing_through_other_links_is_not_a_false_cycle()
    {
        // Chain V1->V2->V3 exists; prepending V0->V1 is VALID. The cycle-detection walk starts at V1 and
        // passes through V2 then V3 — none of which is the new source V0 — so it must NOT throw. This is the
        // exact guard for the `next.To == from` comparison: a flipped comparison would falsely reject this
        // (it would trip on the first non-matching link), and the existing direct-cycle test cannot catch that.
        var registry = new EventKindRegistry()
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text))
            .RegisterUpcaster<V2, V3>(v => new V3(v.Text));

        var extend = () => registry.RegisterUpcaster<V0, V1>(v => new V1(v.Text));

        extend.Should().NotThrow();
    }

    [Fact]
    public void A_genuine_multi_link_cycle_is_rejected()
    {
        // V1->V2->V3 then V3->V1 closes a real loop; the walk from V1 reaches V3 (== the new source) and throws.
        var registry = new EventKindRegistry()
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text))
            .RegisterUpcaster<V2, V3>(v => new V3(v.Text));

        var close = () => registry.RegisterUpcaster<V3, V1>(v => new V1(v.Text));

        close.Should().Throw<ArgumentException>().WithMessage("*cycle*");
    }

    [Fact]
    public void TryGetType_and_TryGetKind_round_trip_a_registration_and_miss_cleanly()
    {
        var registry = new EventKindRegistry().Register<Alpha>("alpha.v1");

        registry.TryGetType("alpha.v1", out var type).Should().BeTrue();
        type.Should().Be<Alpha>();
        registry.TryGetKind(typeof(Alpha), out var kind).Should().BeTrue();
        kind.Should().Be("alpha.v1");

        registry.TryGetType("missing.v1", out var missingType).Should().BeFalse();
        missingType.Should().BeNull();
        registry.TryGetKind(typeof(Beta), out var missingKind).Should().BeFalse();
        missingKind.Should().BeNull();
    }

    // ─── Validate: the wire-time check that every revision reaches a current type (ADR-0010) ────────────

    [Fact]
    public void Validate_passes_for_a_complete_chain_to_the_current_type()
    {
        // V1 (revision) -> V2 -> V3 (current): every link present, the chain lands on a current append type.
        var registry = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterRevision<V1>("evt.v1")
            .RegisterRevision<V2>("evt.v2")
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text))
            .RegisterUpcaster<V2, V3>(v => new V3(v.Text));

        Action act = () => registry.Validate();

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_passes_for_a_registry_with_no_revisions_or_upcasters()
    {
        // The zero-cost path: a consumer that never evolved a kind. Every registered type is its own current
        // terminal, so Validate is a safe no-op (callable unconditionally at startup).
        var registry = new EventKindRegistry()
            .Register<Alpha>("alpha.v1")
            .Register<Beta>("beta.v1");

        Action populated = () => registry.Validate();
        Action empty = () => new EventKindRegistry().Validate();
        populated.Should().NotThrow();
        empty.Should().NotThrow(); // empty registry too
    }

    [Fact]
    public void Validate_names_a_revision_with_no_upcaster_as_its_own_dead_end()
    {
        var registry = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterRevision<V1>("evt.v1");

        var act = registry.Validate;

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Be(
            $"Upcaster chain is unreachable: type {typeof(V1)} has no upcaster to a current type and is not itself a " +
            $"current (append) type. Register the missing RegisterUpcaster link out of {typeof(V1)} (or register " +
            $"{typeof(V1)} as the current type via RegisterCurrent). See Metatron ADR-0010.");
    }

    [Fact]
    public void Validate_names_both_ends_of_a_chain_that_dead_ends_part_way()
    {
        var registry = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterRevision<V1>("evt.v1")
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text));

        var act = registry.Validate;

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Be(
            $"Upcaster chain is unreachable: the upcaster chain from {typeof(V1)} dead-ends at {typeof(V2)}, which has no " +
            "further upcaster and is not a current (append) type. Register the missing RegisterUpcaster link out of " +
            $"{typeof(V2)} (or register {typeof(V2)} as the current type via RegisterCurrent). See Metatron ADR-0010.");
    }

    [Fact]
    public void Validate_walks_an_upcaster_wired_out_of_a_type_never_registered_under_a_kind()
    {
        // V0 is not registered under any kind, yet an upcaster leads out of it to V1, which is not current either. The
        // chain from V0 can never land on an append type, so Validate must catch it rather than skip V0.
        var registry = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterUpcaster<V0, V1>(v => new V1(v.Text));

        var act = registry.Validate;

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($"the upcaster chain from {typeof(V0)} dead-ends at {typeof(V1)}");
    }
}
