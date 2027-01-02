using Opti.Analysis.Collectors;

namespace Opti.Tests;

[Collection("Owned security reader lifetime")]
public sealed class DefenderEvidenceTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 8, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("local", TimeSpan.FromHours(2), "local", "local");
    }

    private static readonly DateOnly Through = new(2026, 3, 7);

    [Fact]
    public void OnlyActiveTypesWithMatchingRecordsUseTheSelectedLocalWeekNotUtcOrFileCounts()
    {
        var result = DefenderEvidence.Inspect(Through, new Clock(),
            () => [(true, false)],
            () => [(1L, true), (2L, true), (2L, true), (3L, false), (4L, true), (5L, true)],
            () =>
            [
                (1L, "20260228220000.000000+000"), // 1 марта, 00:00
                (1L, "20260304120000.000000+120"),
                (2L, "20260307165959.999999-300"), // 7 марта, 23:59
                (3L, "20260303120000.000000+000"), // неактивна
                (4L, "20260228215959.999999+000"),
                (5L, "20260307220000.000000+000")
            ]);
        Assert.Equal(new DefenderEvidence(Through, true, false, 4, 2), result);
    }

    [Fact]
    public void EmptyAndUnreadableListsDifferAndNeitherQueriesHistory()
    {
        int calls = 0;
        var empty = DefenderEvidence.Inspect(Through, new Clock(), () => [], () => [],
            () => { calls++; return []; });
        var denied = DefenderEvidence.Inspect(Through, new Clock(), () => [(false, null)],
            () => throw new UnauthorizedAccessException("fixture-private"), () => { calls++; return []; });
        Assert.Equal(new DefenderEvidence(Through, null, null, 0, null), empty);
        Assert.Equal(new DefenderEvidence(Through, false, null, null, null), denied);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void PartialProviderFailuresDoNotInventDatesOrDiscardActiveStatus()
    {
        var evidence = DefenderEvidence.Inspect(Through, new Clock(),
            () => throw new UnauthorizedAccessException(), () => [(9000000000L, true)],
            () => throw new IOException("fixture-private"));
        Assert.Equal(new DefenderEvidence(Through, null, null, 1, null), evidence);
        var duplicate = DefenderEvidence.Inspect(Through, new Clock(), () => [(true, false), (true, true)],
            () => [(1L, true), (1L, false)], () => []);
        Assert.Equal(new DefenderEvidence(Through, null, null, null, null), duplicate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("20260229120000.000000+000")]
    [InlineData("20260302120000.000000+***")]
    [InlineData("20260302120000.000000+999")]
    [InlineData("20260308120001.000000+000")]
    [InlineData("fixture-private")]
    public void MalformedOrFutureDetectionTimesAreNotReportedAsZero(string? invalid)
    {
        var result = DefenderEvidence.Inspect(Through, new Clock(), () => [(true, true)],
            () => [(1L, true)], () => [(1L, invalid)]);
        Assert.Equal(new DefenderEvidence(Through, true, true, 1, null), result);
    }

    [Fact]
    public void InvalidDayNeverReadsProviderAndLimitsNeverProducePartialZeroes()
    {
        int calls = 0;
        foreach (var day in new[] { DateOnly.MinValue, Through.AddDays(-29), Through.AddDays(2) })
            Assert.Null(DefenderEvidence.Inspect(day, new Clock(),
                () => { calls++; return []; }, () => { calls++; return []; }, () => { calls++; return []; }));
        Assert.Equal(0, calls);

        var tooMany = DefenderEvidence.Inspect(Through, new Clock(), () => [(true, true)],
            () => Enumerable.Range(1, 2000).Select(i => { calls++; return ((long?)i, (bool?)false); }), () => []);
        Assert.Null(tooMany!.ActiveTypes);
        Assert.Equal(257, calls);

        calls = 0;
        var manyDates = DefenderEvidence.Inspect(Through, new Clock(), () => [(true, true)],
            () => [(1L, true)], () => Enumerable.Range(1, 2000)
                .Select(i => { calls++; return ((long?)i, (string?)"20260201120000.000000+000"); }));
        Assert.Equal(1, manyDates!.ActiveTypes);
        Assert.Null(manyDates.RecentTypes);
        Assert.Equal(1025, calls);
    }

    [Fact]
    public void CurrentOnlyNeverRequestsDetectionHistoryEvenWithActiveTypes()
    {
        bool queried = false;
        var evidence = DefenderEvidence.Inspect(Through, new Clock(), () => [(true, true)],
            () => [(1L, true), (1L, true), (2L, false)], () => { queried = true; return []; },
            includeHistory: false);
        Assert.Equal(new DefenderEvidence(Through, true, true, 1, null), evidence);
        Assert.False(queried);
    }

    [Fact]
    public async Task SingleFlightDoesNotStartAnotherProviderWhenAnEarlierCallBlocks()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim(false);
        using var timeout = new CancellationTokenSource();
        var pending = DefenderEvidence.ReadBoundedAsync(ct =>
        {
            entered.SetResult();
            try
            {
                if (!proceed.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
                return new DefenderEvidence(Through, true, true, 0, null);
            }
            finally { done.SetResult(); }
        }, timeout.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            timeout.Cancel();
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            bool called = false;
            Assert.Null(await DefenderEvidence.ReadBoundedAsync(_ =>
            {
                called = true;
                return null;
            }, CancellationToken.None));
            Assert.False(called);
        }
        finally
        {
            proceed.Set();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await DefenderEvidence.WaitForCurrentReadDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
