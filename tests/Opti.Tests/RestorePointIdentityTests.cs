using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class RestorePointIdentityTests
{
    [Theory]
    [InlineData(10u, 11u)] // Старая и новая записи.
    [InlineData(11u, 10u)] // Даже если новая запись встретилась первой.
    [InlineData(11u, 12u)] // Две новых записи с одинаковым описанием.
    public void LabelMustIdentifyExactlyOneNewSequence(uint first, uint second)
    {
        const string requested = "Opti #test";
        var before = new Dictionary<uint, string?> { [10] = "Old" };
        var after = new Dictionary<uint, string?> { [first] = requested, [second] = requested };

        Assert.False(RestorePointEvidence.Confirms(requested, before, after));
        var distinct = new Dictionary<uint, string?> { [first] = requested + "1", [13] = requested };
        Assert.True(RestorePointEvidence.Confirms(requested, before, distinct));
    }

    [Theory]
    [InlineData(true)]  // Изменилось описание старой записи.
    [InlineData(false)] // Сразу две подходящие записи.
    public void ContradictoryIdentityIsNotRetriedIntoSuccess(bool reused)
    {
        int reads = 0, requests = 0;
        string? label = null;
        var restore = new WindowsRestorePointService(
            () => ++reads switch
            {
                1 => new Dictionary<uint, string?> { [10] = "Old" },
                2 when reused => new Dictionary<uint, string?> { [10] = label },
                2 => new Dictionary<uint, string?> { [11] = label, [12] = label },
                _ => new Dictionary<uint, string?> { [11] = label },
            },
            name => { requests++; label = name; return 0; });

        Assert.Null(restore.TryCreate("Opti", out var warning));
        Assert.Contains("не подтверждена", warning);
        Assert.Contains("однозначно", warning);
        Assert.Equal(2, reads);
        Assert.Equal(1, requests);
    }

    [Fact]
    public void BaselineCannotLoseAnOldSequenceDuringTheRequest()
    {
        var shared = new Dictionary<uint, string?> { [10] = "Old" };
        string? label = null;
        var restore = new WindowsRestorePointService(
            () => label is null ? shared : new Dictionary<uint, string?> { [10] = label },
            name => { shared.Clear(); label = name; return 0; });

        Assert.Null(restore.TryCreate("Opti", out var warning));
        Assert.Contains("не подтверждена", warning);
    }

    [Fact]
    public void DelayedReadAlsoRequiresAnUnambiguousLabel()
    {
        int reads = 0, requests = 0;
        string? label = null;
        var restore = new WindowsRestorePointService(
            () => ++reads < 3 ? new Dictionary<uint, string?>()
                : new Dictionary<uint, string?> { [1] = label, [2] = label },
            name => { requests++; label = name; return 0; });

        Assert.Null(restore.TryCreate("Opti", out var warning));
        Assert.Contains("не подтверждена", warning);
        Assert.Equal(3, reads);
        Assert.Equal(1, requests);
    }
}
