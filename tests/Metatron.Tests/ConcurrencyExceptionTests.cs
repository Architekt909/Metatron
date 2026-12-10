namespace Metatron.Tests;

/// <summary>
/// <see cref="ConcurrencyException"/> (Metatron ADR-0013) carries the stream and both versions in typed
/// properties AND names them in its message, so a failed optimistic-concurrency append is actionable for
/// a consumer's reload-and-retry logic.
/// </summary>
public sealed class ConcurrencyExceptionTests
{
    [Fact]
    public void Carries_the_stream_and_versions_in_properties_and_message()
    {
        var ex = new ConcurrencyException("orders-7", expectedStreamVersion: 3, actualStreamVersion: 5);

        ex.StreamId.Should().Be("orders-7");
        ex.ExpectedStreamVersion.Should().Be(3);
        ex.ActualStreamVersion.Should().Be(5);
        // Each number is checked in its role, so a message that swapped the two versions fails.
        ex.Message.Should().Contain("'orders-7'").And.Contain("at version 5").And.Contain("expected 3");
        ex.Should().BeAssignableTo<InvalidOperationException>("pre-ADR-0013 catch sites must keep working");
    }
}
