using System.Runtime.InteropServices;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class BrowserMemorySnapshotTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset Stamp = new(2031, 2, 3, 4, 5, 6, TimeSpan.Zero);

    [Fact]
    public void DocumentedNativeStructuresHaveExpectedPlatformOffsets()
    {
        bool x64 = IntPtr.Size == 8;
        Assert.Equal(x64 ? 80 : 44, Marshal.SizeOf<ProcessMemoryNative.ProcessMemoryCountersEx>());
        Assert.Equal(x64 ? 96 : 56, Marshal.SizeOf<ProcessMemoryNative.ProcessMemoryCountersEx2>());
        Assert.Equal(x64 ? 72 : 40, Marshal.OffsetOf<ProcessMemoryNative.ProcessMemoryCountersEx>(
            nameof(ProcessMemoryNative.ProcessMemoryCountersEx.PrivateUsage)).ToInt32());
        Assert.Equal(x64 ? 80 : 44, Marshal.OffsetOf<ProcessMemoryNative.ProcessMemoryCountersEx2>(
            nameof(ProcessMemoryNative.ProcessMemoryCountersEx2.PrivateWorkingSetSize)).ToInt32());
        Assert.Equal(x64 ? 88 : 48, Marshal.OffsetOf<ProcessMemoryNative.ProcessMemoryCountersEx2>(
            nameof(ProcessMemoryNative.ProcessMemoryCountersEx2.SharedCommitUsage)).ToInt32());
        Assert.Equal(x64 ? 568 : 556, Marshal.SizeOf<ProcessMemoryNative.ProcessEntry>());
        Assert.Equal(x64 ? 44 : 36, Marshal.OffsetOf<ProcessMemoryNative.ProcessEntry>(
            nameof(ProcessMemoryNative.ProcessEntry.ExeFile)).ToInt32());
    }

    [Theory]
    [InlineData(19044, 5000, false)]
    [InlineData(19045, 0, false)]
    [InlineData(19045, 3515, false)]
    [InlineData(19045, 3516, true)]
    [InlineData(22000, 3000, false)]
    [InlineData(22621, 2360, false)]
    [InlineData(22621, 2361, true)]
    [InlineData(22631, 0, true)]
    [InlineData(26100, 0, true)]
    public void OldOrUnverifiedClientBuildsDoNotPromoteExOnlyCounters(int build, int revision, bool accepted) =>
        Assert.Equal(accepted, ProcessMemoryNative.SupportsPrivateWorkingSet(build, revision));

    [Fact]
    public void ExAndEx2DecodeDifferentCountersAndUnknownIsNotZero()
    {
        Assert.Equal(new ProcessMemoryCounters(3 * GiB, 8 * GiB, 7 * GiB),
            ProcessMemoryNative.Validate(new(3 * GiB, 8 * GiB, 7 * GiB)));
        var fallback = Assert.IsType<ProcessMemoryCounters>(ProcessMemoryNative.Decode(1000, 3000, nuint.MaxValue));
        Assert.Null(fallback.PrivateResidentBytes);
        Assert.Equal(3000L, fallback.PrivateCommitBytes);
        Assert.Equal(1000L, fallback.WorkingSetBytes);
        var actualZero = Assert.IsType<ProcessMemoryCounters>(ProcessMemoryNative.Decode(1000, 4000, 0));
        Assert.Equal(0L, actualZero.PrivateResidentBytes);
        Assert.Null(ProcessMemoryNative.Decode(nuint.MaxValue, nuint.MaxValue, nuint.MaxValue));
        // No guessed private resident from working set/commit; contradictory subsets fail closed.
        Assert.Equal(new ProcessMemoryCounters(null, 500L, 1000L), ProcessMemoryNative.Decode(1000, 500, 1001));
        Assert.Equal(new ProcessMemoryCounters(null, 200L, null), ProcessMemoryNative.Validate(new(100, 200, -1)));
        Assert.Null(ProcessMemoryNative.Validate(new(-1, -1, -1)));
    }

    [Theory]
    [InlineData("Chrome.EXE", BrowserProcessImage.Chrome)]
    [InlineData("msedge.exe", BrowserProcessImage.Edge)]
    [InlineData("firefox.exe", BrowserProcessImage.Firefox)]
    [InlineData("brave.exe", BrowserProcessImage.Brave)]
    [InlineData("opera.exe", BrowserProcessImage.Opera)]
    [InlineData("vivaldi.exe", BrowserProcessImage.Vivaldi)]
    [InlineData("chromium.exe", BrowserProcessImage.Chromium)]
    [InlineData("msedgewebview2.exe", BrowserProcessImage.Other)]
    [InlineData(@"C:\private\chrome.exe", BrowserProcessImage.Other)]
    [InlineData("chrome.exe.fake", BrowserProcessImage.Other)]
    [InlineData("chromedriver.exe", BrowserProcessImage.Other)]
    public void OnlyWholeAllowlistedBasenamesAreClassified(string name, BrowserProcessImage expected) =>
        Assert.Equal(expected, ProcessMemoryNative.ClassifySnapshotBasename(name));

    private sealed class FakeHandle(ProcessMemoryLifetime? before, ProcessMemoryLifetime? after, BrowserProcessImage? image,
        ProcessMemoryCounters? counters) : IProcessMemoryReadHandle
    {
        private int _identityReads;
        public int CounterReads { get; private set; }
        public int NameReads { get; private set; }
        public bool Disposed { get; private set; }
        public ProcessMemoryLifetime? ReadLiveIdentity() => _identityReads++ == 0 ? before : after;
        public BrowserProcessImage? ReadBrowserImage() { NameReads++; return image; }
        public ProcessMemoryCounters? ReadCounters() { CounterReads++; return counters; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void SameLiveLifetimeAndBrowserLabelPermitOnlyTheReadCounters()
    {
        var life = new ProcessMemoryLifetime(123, 1000);
        var counters = new ProcessMemoryCounters(100, 400, 200);
        var handle = new FakeHandle(life, life, BrowserProcessImage.Chrome, counters);
        Assert.Equal(counters, ProcessMemoryNative.ReadChecked(new(123, BrowserProcessImage.Chrome), 1001, _ => handle));
        Assert.True(handle.Disposed);
        Assert.Equal(1, handle.NameReads);
        Assert.Equal(1, handle.CounterReads);

        var anonymous = new FakeHandle(life, life, null, counters);
        Assert.Equal(counters, ProcessMemoryNative.ReadChecked(new(123, BrowserProcessImage.Other), 1001, _ => anonymous));
        Assert.Equal(0, anonymous.NameReads);
        Assert.True(anonymous.Disposed);
    }

    [Fact]
    public void ExitedReusedOrMisclassifiedProcessNeverContributesEvenWithPlausibleCounters()
    {
        var life = new ProcessMemoryLifetime(123, 1000);
        var sample = new ProcessMemoryCounters(100, 400, 200);
        var handles = new[]
        {
            new FakeHandle(null, life, BrowserProcessImage.Chrome, sample),
            new FakeHandle(new(124, 1000), life, BrowserProcessImage.Chrome, sample),
            new FakeHandle(new(123, 1002), new(123, 1002), BrowserProcessImage.Chrome, sample),
            new FakeHandle(life, life, BrowserProcessImage.Edge, sample),
            new FakeHandle(life, life, null, sample),
            new FakeHandle(life, null, BrowserProcessImage.Chrome, sample),
            new FakeHandle(life, new(123, 1002), BrowserProcessImage.Chrome, sample),
            new FakeHandle(life, life, BrowserProcessImage.Chrome, null),
        };
        foreach (var handle in handles)
        {
            Assert.Null(ProcessMemoryNative.ReadChecked(new(123, BrowserProcessImage.Chrome), 1001, _ => handle));
            Assert.True(handle.Disposed);
        }
        Assert.All(handles.Take(5), h => Assert.Equal(0, h.CounterReads));
        Assert.Null(ProcessMemoryNative.ReadChecked(new(123, BrowserProcessImage.Chrome), 1001, _ => null));
        Assert.Null(ProcessMemoryNative.ReadChecked(new(123, BrowserProcessImage.Chrome), 1001,
            _ => throw new UnauthorizedAccessException("private synthetic identity")));
    }

    private static ProcessMemoryProbeBatch Batch() => new(Stamp, 40, true, true, true, false,
    [
        new(BrowserProcessImage.Chrome, true, new(3 * GiB, 8 * GiB, 7 * GiB)),
        new(BrowserProcessImage.Chrome, true, new(null, 6 * GiB, 7 * GiB)), // EX fallback
        new(BrowserProcessImage.Chrome, true, null), // denied/exited
        new(BrowserProcessImage.Edge, true, new(2 * GiB, 4 * GiB, 4 * GiB)),
        new(BrowserProcessImage.Other, true, new(1 * GiB, 5 * GiB, 2 * GiB)),
        new(BrowserProcessImage.Firefox, false, null), // budget reached
    ]);

    [Fact]
    public void PartialBrowserGroupSeparatesSharedWorkingSetCommitAndPrivateResident()
    {
        var s = Assert.IsType<ProcessMemorySnapshot>(ProcessMemoryCollector.Project(Batch()));
        Assert.True(s.IsValid);
        Assert.Equal(6, s.EnumeratedProcesses);
        Assert.Equal(5, s.AttemptedProcesses);
        Assert.Equal(4, s.StableProcesses);
        Assert.Equal(1, s.FailedProcesses);
        Assert.Equal(3, s.PrivateResidentCovered);
        Assert.Equal(4, s.PrivateCommitCovered);
        Assert.Equal(4, s.WorkingSetCovered);
        var chrome = Assert.Single(s.Browsers, g => g.Kind == BrowserMemoryKind.Chrome);
        Assert.Equal(new ProcessMemoryMetric(1, 3 * GiB), chrome.PrivateResident);
        Assert.Equal(new ProcessMemoryMetric(2, 14 * GiB), chrome.PrivateCommit);
        Assert.Equal(new ProcessMemoryMetric(2, 14 * GiB), chrome.SharedInclusiveWorkingSet);
        Assert.Equal(3, chrome.EnumeratedProcesses);
        Assert.Equal(1, chrome.FailedProcesses);
        var firefox = Assert.Single(s.Browsers, g => g.Kind == BrowserMemoryKind.Firefox);
        Assert.Equal(new ProcessMemoryMetric(0, null), firefox.PrivateResident);
        Assert.Equal(0, firefox.AttemptedProcesses);
        Assert.Equal(new long[] {3 * GiB, 2 * GiB, GiB}, s.LargestPrivateResidentBytes);
        Assert.Equal(new long[] {8 * GiB, 6 * GiB, 5 * GiB, 4 * GiB}, s.LargestPrivateCommitBytes);
        var lines = ProcessMemoryEvidence.Describe(s).ToArray();
        Assert.Contains(lines, l => l.Contains("chrome.exe") && l.Contains("Частная ОЗУ: 3 ГиБ (1/3 процессов)") &&
            l.Contains("private commit: 14 ГиБ (2/3 процессов)") && l.Contains("сумма рабочих наборов: 14 ГиБ"));
        Assert.Contains(lines, l => l.Contains("рабочих наборов может повторно учитывать общие страницы") && l.Contains("не объём освобождаемой ОЗУ"));
        Assert.Contains(lines, l => l.Contains("Роли процессов, вкладки и расширения не определялись"));
    }

    [Fact]
    public void MalformedSourceAndClockDisagreementNeverPublishPrivateNumbers()
    {
        var batch = Batch();
        Assert.Null(ProcessMemoryCollector.Project(batch with { Rows = [new(BrowserProcessImage.Chrome, false, new(1, 2, 3))] }));
        Assert.Null(ProcessMemoryCollector.Project(batch with { Rows = [new((BrowserProcessImage)99, true, new(1, 2, 3))] }));
        var clock = Assert.IsType<ProcessMemorySnapshot>(ProcessMemoryCollector.Project(batch with { ClockUncertain = true }));
        Assert.True(clock.IsValid);
        Assert.Equal(0, clock.StableProcesses);
        Assert.Empty(clock.LargestPrivateResidentBytes);
        Assert.All(clock.Browsers, g => Assert.Null(g.PrivateResident.SumBytes));
        Assert.Contains("нет надёжного снимка", Assert.Single(ProcessMemoryEvidence.Describe(clock)));
        var unavailable = ProcessMemoryCollector.Collect(() => throw new UnauthorizedAccessException("private-name"), new Clock());
        Assert.True(unavailable.IsValid);
        Assert.False(unavailable.EnumerationSucceeded);
        Assert.Empty(unavailable.Browsers);
        Assert.Empty(unavailable.LargestPrivateCommitBytes);
    }

    [Fact]
    public void ForgedOrInconsistentDeserializedMetricsAreNotPresented()
    {
        var s = ProcessMemoryCollector.Project(Batch())!;
        var chrome = s.Browsers[0];
        var invalid = new[]
        {
            s with { EnumeratedProcesses = ProcessMemorySnapshot.MaximumProcesses + 1 },
            s with { StableProcesses = s.AttemptedProcesses + 1 },
            s with { LargestPrivateResidentBytes = [GiB, 3 * GiB, 2 * GiB] },
            s with { LargestPrivateCommitBytes = [] },
            s with { Browsers = [chrome with { Kind = BrowserMemoryKind.Unknown }] },
            s with { Browsers = [chrome, chrome] },
            s with { Browsers = [chrome with { PrivateResident = new(1, -1) }] },
            s with { Browsers = [chrome with { PrivateResident = new(2, 15 * GiB) }] },
            s with { Browsers = [chrome with { PrivateCommit = new(0, 1) }] },
            s with { ClockUncertain = true },
        };
        Assert.All(invalid, row =>
        {
            Assert.False(row.IsValid);
            Assert.Contains("нет надёжного снимка", Assert.Single(ProcessMemoryEvidence.Describe(row)));
            Assert.False(ProcessMemoryEvidence.HasMeasuredChrome(row));
        });
    }

    [Fact]
    public void OrdinaryProfileRoundTripStoresOnlyFixedLabelsAndAnonymousRanks()
    {
        var p = new SystemProfile { Memory = new() { ProcessMemory = ProcessMemoryCollector.Project(Batch()) } };
        string json = OptiJson.Serialize(p);
        var saved = OptiJson.Deserialize<SystemProfile>(json).Memory.ProcessMemory!;
        Assert.True(saved.IsValid);
        Assert.Equal(p.Memory.ProcessMemory!.LargestPrivateResidentBytes, saved.LargestPrivateResidentBytes);
        Assert.Equal(p.Memory.ProcessMemory.Browsers, saved.Browsers);
        Assert.Empty(p.Memory.TopConsumers);
        var legacy = OptiJson.Deserialize<SystemProfile>("""{"memory":{"totalMb":16384,"availableMb":1024,"topConsumers":[{"name":"private-legacy","workingSetMb":2048}]}}""");
        Assert.Null(legacy.Memory.ProcessMemory);
        // Legacy source evidence is still useful as an explicitly shared-inclusive estimate, without a raw name.
        var finding = Assert.Single(SystemAnalyzer.FromProfile(legacy).Findings, f => f.Id == "RAM_PRESSURE");
        Assert.Contains(finding.Evidence, l => l.Contains("старый снимок") && l.Contains("не объём освобождаемой ОЗУ"));
        Assert.DoesNotContain(finding.Evidence, l => l.Contains("private-legacy"));
        Assert.DoesNotContain(finding.ManualSteps, l => l.StartsWith("Chrome: Shift+Esc", StringComparison.Ordinal));
    }

    [Fact]
    public void BrowserSpecificGuidanceRequiresMeasuredChromeAndActualSystemPressure()
    {
        var p = new SystemProfile { Memory = new()
        {
            Pressure = new(Stamp, 32 * GiB, 2 * GiB, 20 * GiB, 40 * GiB),
            ProcessMemory = ProcessMemoryCollector.Project(Batch()),
        } };
        var finding = Assert.Single(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
        Assert.Contains(finding.ManualSteps, l => l.StartsWith("Chrome: Shift+Esc", StringComparison.Ordinal));
        Assert.Contains(finding.ManualSteps, l => l.Contains("экономию памяти"));
        Assert.Contains(finding.ManualSteps, l => l.Contains("одинаковой нагрузке") && l.Contains("не замер прироста FPS"));
        Assert.Contains("https://support.google.com/chrome/answer/12929150", finding.Links);
        Assert.Empty(finding.FixIds);
        Assert.False(finding.IsHardwareLimitation);
        p.Memory.Pressure = p.Memory.Pressure with { PhysicalAvailableBytes = 16 * GiB };
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
        Assert.Contains(ProcessMemoryEvidence.Describe(p.Memory.ProcessMemory), l => l.Contains("chrome.exe"));
        p.Memory.Pressure = p.Memory.Pressure with { PhysicalAvailableBytes = 2 * GiB };
        p.Memory.ProcessMemory = ProcessMemoryCollector.Project(Batch() with { Rows = [new(BrowserProcessImage.Chrome, true, null)] });
        finding = Assert.Single(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
        Assert.DoesNotContain(finding.ManualSteps, l => l.StartsWith("Chrome: Shift+Esc", StringComparison.Ordinal));
    }

    [Fact]
    public void AnalysisDetailsShowBrowserMemoryEvenWithoutPressureAndNoActions()
    {
        var dir = Directory.CreateTempSubdirectory("opti-browser-memory-fixture-");
        try
        {
            var service = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new MainViewModel(service).Analysis;
            var p = new SystemProfile { Memory = new()
            {
                Pressure = new(Stamp, 32 * GiB, 16 * GiB, 20 * GiB, 40 * GiB),
                ProcessMemory = ProcessMemoryCollector.Project(Batch()),
            } };
            page.Load(new TuneSession { Profile = p, Findings = SystemAnalyzer.FromProfile(p).Findings }, []);
            Assert.Contains(page.ProfileLines, l => l.Contains("chrome.exe") && l.Contains("Частная ОЗУ"));
            Assert.Contains(page.ProfileLines, l => l.Contains("Крупнейшие анонимные записи"));
            Assert.Contains(page.ProfileLines, l => l.StartsWith("Chrome: Shift+Esc", StringComparison.Ordinal) &&
                l.Contains("общий PID — одна группа", StringComparison.Ordinal) && l.Contains("не складывайте", StringComparison.Ordinal));
            Assert.DoesNotContain(page.Findings, f => f.Finding.Id == "RAM_PRESSURE");
            Assert.Empty(service.Journal.GetAll());
            Assert.Empty(service.Opened);
            Assert.False(service.Restarted);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Stamp; }
}
