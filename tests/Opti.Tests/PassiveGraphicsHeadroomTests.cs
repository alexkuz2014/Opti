namespace Opti.Tests;

public sealed class PassiveGraphicsHeadroomTests
{
    // One xUnit entry runs the exact standalone fixture (54 fail-fast assertions).
    // No OS/native provider or user application is acquired by this fixture.
    [Fact]
    public void PureHeadroomDecisionAndQualityGuards() =>
        global::PassiveGraphicsHeadroomFixture.RunAll();
}
