using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Opti.Native;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Reports;
using Opti.Workflow.Stutter;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Separate opt-in, read-only qualification on a disposable hosted Windows x64 worker.
/// No production configuration write, display/device creation, capture, game/foreign process access,
/// installer, DLL load for the synthetic EXE, or actual game performance evidence. Ordinary/DEV tests
/// never activate the native fixture. A passing test without its exactly scoped marker is not a native receipt.</summary>
public sealed class WindowsNextReadOnlyQualificationTests(ITestOutputHelper output)
{
    internal const string Gate = "OPTI_HOSTED_NEXT_READONLY_WITNESS";
    private const long MaxBytes = 16L * 1024 * 1024 * 1024 * 1024;
    private static bool Enabled()
    {
        if (Environment.GetEnvironmentVariable(Gate) != "1") return false;
        Check(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && RuntimeInformation.ProcessArchitecture == Architecture.X64,
            "host-platform");
        Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
            Environment.GetEnvironmentVariable("RUNNER_ARCH") == "X64" &&
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY_ID") == "1449877776", "host-identity");
        Check(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().All(item =>
            item.Key is string key && (!key.StartsWith("OPTI_", StringComparison.OrdinalIgnoreCase) ||
            key.Equals(Gate, StringComparison.OrdinalIgnoreCase) || item.Value as string != "1")), "exclusive-gate");
        return true;
    }

    [Fact]
    public async Task OptInActualDxCoreAdapterReadTypedOptionalCoverage()
    {
        if (!Enabled()) return;
        var start = DateTimeOffset.UtcNow;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        // Exactly the production read-only follow-up service, no direct test-only native ABI call.
        // It owns its actual COM worker and does not retry if the provider is unavailable or late.
        GpuAdapterMemoryObservation result;
        try { result = await new WindowsGpuResourceObservationService().ReadAsync(limit.Token).WaitAsync(TimeSpan.FromSeconds(7)); }
        catch (Exception) { throw new InvalidOperationException("Next read-only witness failed: dxcore-service"); }
        var receipt = ValidateGpu(result, start, DateTimeOffset.UtcNow);
        output.WriteLine(receipt.Marker());
        Check(receipt.Availability != GpuResourceAvailability.Failed && receipt.Reason != GpuResourceReason.Busy &&
            receipt.Reason != GpuResourceReason.PlatformUnavailable, "dxcore-source-failed-or-host-busy");
    }

    internal readonly record struct GpuCoverageReceipt(GpuResourceAvailability Availability, GpuResourceReason Reason,
        int Segments, int Pairs, int Clocks)
    {
        // Typed failure/absence stays absence. A host without compatible hardware or memory clock
        // support cannot mint a positive marker merely by exiting successfully.
        internal string Marker() => $"OPTI_HOSTED_NEXT_DXCORE_V1={(Segments > 0 ? "OBSERVED" : Availability == GpuResourceAvailability.Failed || Reason is GpuResourceReason.Busy or GpuResourceReason.PlatformUnavailable ? "FAILED" : "NO_EVIDENCE")};serviceInvoked:1;availability:{Availability};reason:{Reason};segments:{Segments};pairs:{Pairs};clocks:{Clocks};target:0;frames:0";
    }

    internal static GpuCoverageReceipt ValidateGpu(GpuAdapterMemoryObservation r, DateTimeOffset start, DateTimeOffset end)
    {
        Check(end >= start && Enum.IsDefined(r.Availability) && Enum.IsDefined(r.Reason) &&
            !r.HasTargetAssociation && !r.HasNativeFrameEvidence && r.GpuUtilizationPercent is null &&
            r.GpuUtilizationAvailability == GpuResourceAvailability.Unavailable, "dxcore-no-target");
        if (r.Coverage is not { } c)
        {
            Check(r.CapturedAtUtc is null && r.Rows.Count == 0 && (r.Availability, r.Reason) is
                (GpuResourceAvailability.Unavailable, GpuResourceReason.PlatformUnavailable or GpuResourceReason.ApiUnavailable or GpuResourceReason.Busy) or
                (GpuResourceAvailability.Unknown, GpuResourceReason.BudgetElapsed or GpuResourceReason.TopologyChanged or GpuResourceReason.BoundsExceeded) or
                (GpuResourceAvailability.Failed, GpuResourceReason.EnumerationFailed), "dxcore-empty");
            return new(r.Availability, r.Reason, 0, 0, 0);
        }
        Check(r.CapturedAtUtc is { } time && time.Offset == TimeSpan.Zero && start <= time && time <= end &&
            c.EnumeratedLogical is >= 0 and <= 8 && c.ConfirmedHardwareLogical >= 0 && c.ExcludedSoftwareLogical >= 0 &&
            c.UnresolvedLogical >= 0 && c.ConfirmedHardwareLogical <= c.EnumeratedLogical &&
            c.ExcludedSoftwareLogical <= c.EnumeratedLogical - c.ConfirmedHardwareLogical &&
            c.UnresolvedLogical <= c.EnumeratedLogical - c.ExcludedSoftwareLogical && c.EnumeratedPhysical is >= 0 and <= 16 &&
            c.EnumeratedPhysical == r.Rows.Count && c.ValidDedicated >= 0 && c.ValidShared >= 0 &&
            c.ValidDedicated <= c.EnumeratedPhysical && c.ValidShared <= c.EnumeratedPhysical, "dxcore-coverage");
        var captured = r.CapturedAtUtc!.Value;
        int resolved = c.EnumeratedLogical - c.ExcludedSoftwareLogical - c.UnresolvedLogical;
        Check(resolved >= 0 && resolved <= c.ConfirmedHardwareLogical && resolved <= c.EnumeratedPhysical &&
            c.EnumeratedPhysical <= resolved * 8, "dxcore-resolution");
        int validDedicated = 0, validShared = 0, pairs = 0, clocks = 0;
        var ordinals = new HashSet<(int, int)>();
        foreach (var row in r.Rows)
        {
            Check(row.LogicalOrdinal >= 1 && row.LogicalOrdinal <= c.EnumeratedLogical && row.PhysicalOrdinal is >= 1 and <= 8 &&
                ordinals.Add((row.LogicalOrdinal, row.PhysicalOrdinal)) && Enum.IsDefined(row.LogicalVendor), "dxcore-ordinal");
            validDedicated += ValidateSegment(row.Dedicated) ? 1 : 0;
            validShared += ValidateSegment(row.Shared) ? 1 : 0;
            if (row.Capacity is { } cap)
                Check(new[] { cap.DedicatedAdapterBytes, cap.DedicatedSystemBytes, cap.SharedSystemLimitBytes }.All(n => n is null or (>= 0 and <= MaxBytes)), "dxcore-capacity");
            if (row.DedicatedPair is { } pair)
            {
                pairs++;
                Check(c is { EnumeratedLogical: 1, ConfirmedHardwareLogical: 1, ExcludedSoftwareLogical: 0, UnresolvedLogical: 0,
                        EnumeratedPhysical: 1, ValidDedicated: 1, ValidShared: 1 } && row is { LogicalOrdinal: 1, PhysicalOrdinal: 1, LogicalIntegrated: false,
                        Capacity: { DedicatedAdapterBytes: > 0 and <= MaxBytes, DedicatedSystemBytes: 0 },
                        Dedicated: { Availability: GpuResourceAvailability.Available }, Shared: { Availability: GpuResourceAvailability.Available } } &&
                    row.Dedicated.ResidentBytes <= row.Capacity.DedicatedAdapterBytes && pair.SecondCommittedBytes is >= 0 and <= MaxBytes &&
                    pair.SecondResidentBytes >= 0 && pair.SecondResidentBytes <= row.Capacity.DedicatedAdapterBytes &&
                    pair.FirstUtc.Offset == TimeSpan.Zero && pair.SecondUtc.Offset == TimeSpan.Zero &&
                    start <= pair.FirstUtc && pair.SecondUtc <= captured && pair.ElapsedMilliseconds is >= 200 and <= 2000,
                    "dxcore-pair");
                double elapsed = (pair.SecondUtc - pair.FirstUtc).TotalMilliseconds;
                Check(elapsed is >= 200 and <= 2000 && Math.Abs(elapsed - pair.ElapsedMilliseconds) <= 100, "dxcore-pair-clock");
            }
            if (row.MemoryClock is { } clock)
            {
                clocks++;
                Check(row.DedicatedPair is { } clockPair && clock.FrequencyHz is > 0 and <= GpuMemoryClockReading.MaximumPlausibleHz &&
                    clock.CapturedUtc.Offset == TimeSpan.Zero && clock.CapturedUtc >= clockPair.SecondUtc && clock.CapturedUtc <= captured &&
                    clock.CapturedUtc - clockPair.FirstUtc <= TimeSpan.FromSeconds(2), "dxcore-memory-clock");
            }
        }
        var groups = r.Rows.GroupBy(row => row.LogicalOrdinal).ToArray();
        Check(groups.Length == resolved && groups.All(g => g.Select(x => x.PhysicalOrdinal).Order().SequenceEqual(Enumerable.Range(1, g.Count())) &&
            g.Select(x => (x.LogicalVendor, x.LogicalIntegrated)).Distinct().Count() == 1 &&
            (g.Count() == 1 || g.All(x => x.Capacity is null))) &&
            validDedicated == c.ValidDedicated && validShared == c.ValidShared && pairs <= 1 && clocks <= pairs, "dxcore-counts");
        int segments = validDedicated + validShared;
        var expected = segments > 0 ? (c.UnresolvedLogical == 0 && segments == c.EnumeratedPhysical * 2 ?
            (GpuResourceAvailability.Available, GpuResourceReason.None) :
            (GpuResourceAvailability.Partial, c.UnresolvedLogical > 0 ? GpuResourceReason.IncompleteAdapterEnumeration : GpuResourceReason.SegmentQueriesUnavailable)) :
            c.ConfirmedHardwareLogical == 0 && c.UnresolvedLogical == 0 ?
            (GpuResourceAvailability.Unavailable, GpuResourceReason.NoCompatibleHardware) : c.UnresolvedLogical > 0 ?
            (GpuResourceAvailability.Unknown, GpuResourceReason.IncompleteAdapterEnumeration) :
            (r.Rows.SelectMany(row => new[] { row.Dedicated.Availability, row.Shared.Availability }).Contains(GpuResourceAvailability.Failed) ? GpuResourceAvailability.Failed :
             r.Rows.SelectMany(row => new[] { row.Dedicated.Availability, row.Shared.Availability }).Contains(GpuResourceAvailability.Unknown) ? GpuResourceAvailability.Unknown : GpuResourceAvailability.Unavailable,
             GpuResourceReason.SegmentQueriesUnavailable);
        Check((r.Availability, r.Reason) == expected, "dxcore-outcome");
        return new(r.Availability, r.Reason, segments, pairs, clocks);
    }

    private static bool ValidateSegment(GpuMemorySegmentReading segment)
    {
        Check(Enum.IsDefined(segment.Availability) && segment.Availability != GpuResourceAvailability.Partial, "dxcore-segment");
        bool available = segment.Availability == GpuResourceAvailability.Available;
        Check(available ? segment.CommittedBytes is >= 0 and <= MaxBytes && segment.ResidentBytes is >= 0 and <= MaxBytes :
            segment.CommittedBytes is null && segment.ResidentBytes is null, "dxcore-segment-values");
        return available;
    }

    [Fact]
    public void SyntheticReceiptClassifierDoesNotMintNativeEvidenceFromUnknownOrMalformed()
    {
        var start = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddSeconds(1);
        var empty = ValidateGpu(GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable), start, end);
        Assert.Equal(GpuResourceAvailability.Unavailable, empty.Availability);
        Assert.Equal(0, empty.Segments);
        var absent = new GpuAdapterMemoryObservation(GpuResourceAvailability.Unavailable, GpuResourceReason.NoCompatibleHardware,
            end, new(1, 0, 1, 0, 0, 0, 0), []);
        Assert.Equal(0, ValidateGpu(absent, start, end).Segments);
        Assert.Throws<InvalidOperationException>(() => ValidateGpu(
            GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.NoCompatibleHardware), start, end));
        var row = new GpuAdapterMemoryRow(1, 1, GpuResourceVendor.Other, false,
            new(GpuResourceAvailability.Available, 10, 5), new(GpuResourceAvailability.Available, 0, 0))
        {
            Capacity = new(20, 0, 40), DedicatedPair = new(start.AddMilliseconds(10), start.AddMilliseconds(260), 250, 10, 5),
            MemoryClock = new(start.AddMilliseconds(300), 1_000_000_000)
        };
        GpuAdapterMemoryObservation Observe(GpuAdapterMemoryRow r, GpuResourceAvailability availability = GpuResourceAvailability.Available) =>
            new(availability, GpuResourceReason.None, end, new(1, 1, 0, 0, 1, 1, 1), [r]);
        var reported = ValidateGpu(Observe(row), start, end);
        Assert.Equal(GpuResourceAvailability.Available, reported.Availability);
        Assert.Equal((2, 1, 1), (reported.Segments, reported.Pairs, reported.Clocks));
        Assert.Equal(0, ValidateGpu(Observe(row with { MemoryClock = null }), start, end).Clocks);
        Assert.Throws<InvalidOperationException>(() => ValidateGpu(Observe(row with { DedicatedPair = null }), start, end));
        Assert.Throws<InvalidOperationException>(() => ValidateGpu(Observe(row with { MemoryClock = new(end, 0) }), start, end));
        Assert.Throws<InvalidOperationException>(() => ValidateGpu(Observe(row, GpuResourceAvailability.Unknown), start, end));
        Assert.Throws<InvalidOperationException>(() => ValidateGpu(Observe(row with
        { Shared = new(GpuResourceAvailability.Unavailable, 0, 0) }), start, end));
    }

    [Fact]
    public void SyntheticOwnedImageMetadataFixtureMatchesExactIntendedScope()
    {
        byte[] image = SyntheticX64Image();
        var result = GameExecutableRuntimeReview.Inspect(new MemoryStream(image, writable: false));
        Assert.Equal(new ExecutableRuntimeReview(ExecutableRuntimeReviewStatus.Complete, ExecutableMachine.X64, true), result);
        // Clear its terminating descriptor bound so the positive prefix does not survive malformed data.
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(128 + 24 + 112 + 12), 20);
        var malformed = GameExecutableRuntimeReview.Inspect(new MemoryStream(image, writable: false));
        Assert.Equal(new ExecutableRuntimeReview(ExecutableRuntimeReviewStatus.Malformed), malformed);
    }

    [Fact]
    public async Task OptInActualSelectedOwnedSyntheticExeReadAndFileCustody()
    {
        if (!Enabled()) return;
        string? path = null;
        byte[] image = SyntheticX64Image();
        bool completed = false;
        string phase = "owned-path";
        try
        {
            // No directory-wide traversal, no private paths emitted by the test. The actual reader
            // checks all ancestors and refuses redirected storage. Create only one unique owned file.
            var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
            Check(!string.IsNullOrWhiteSpace(temp) && Path.IsPathFullyQualified(temp) && Directory.Exists(temp), phase);
            string chosen = Path.Combine(Path.GetFullPath(temp!), "OptiReadOnlyWitness-" + Guid.NewGuid().ToString("N") + ".exe");
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(chosen)!); dir is not null; dir = dir.Parent)
                Check((dir.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) == FileAttributes.Directory, phase);
            Check(new DriveInfo(Path.GetPathRoot(chosen)!).DriveType == DriveType.Fixed, phase);
            phase = "owned-create";
            await using (var stream = new FileStream(chosen, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { path = chosen; await stream.WriteAsync(image); }
            phase = "selected-read";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await GameExecutableRuntimeReview.ReadSelectedAsync(chosen, timeout.Token).WaitAsync(TimeSpan.FromSeconds(9));
            Check(result is { Status: ExecutableRuntimeReviewStatus.Complete, Machine: ExecutableMachine.X64, HasVisualCppV14DirectImport: true }, phase);
            Check(ExactOwnedBytes(chosen, image), "owned-content");
            // Independently qualify actual shared Windows file custody helper. Do not write to the
            // file even if an unexpected competing writer handle could be acquired. This checks one
            // ordinary Windows share denial, not race-proof identity or a general filesystem sandbox.
            phase = "share-denial";
            var share = await StuttometerReportFile.ReadLocalAsync(chosen, [".exe"], (stream, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                bool denied;
                try { using var other = new FileStream(chosen, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); denied = false; }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { denied = true; }
                return Task.FromResult(new ShareWitness(denied));
            }, timeout.Token).WaitAsync(TimeSpan.FromSeconds(9));
            Check(share is { Denied: true } && ExactOwnedBytes(chosen, image), phase);
            phase = "selected-cancel";
            using var stopped = new CancellationTokenSource(); stopped.Cancel();
            try { await GameExecutableRuntimeReview.ReadSelectedAsync(chosen, stopped.Token); throw new InvalidOperationException(); }
            catch (OperationCanceledException) { }
            completed = true;
            phase = "owned-delete";
            // Only retire our single exact known-byte fixture after complete checks. On any failure
            // leave the isolated worker's fixture alone; no deletion by glob, no shared directory cleanup.
            Check(ExactOwnedBytes(chosen, image), phase);
            File.Delete(chosen);
            try { _ = File.GetAttributes(chosen); throw new InvalidOperationException(); }
            catch (FileNotFoundException) { }
            path = null;
        }
        catch (Exception) { throw new InvalidOperationException("Next read-only witness failed: " + phase); }
        Check(completed && path is null, "owned-retired");
        output.WriteLine("OPTI_HOSTED_NEXT_EXE_V1=PASS;selectedRead:1;machine:x64;directV14:1;shareDenial:1;unchanged:1;cancel:1;retired:1;launch:0;registryWrite:0;installer:0;compatibility:0");
    }

    private sealed record ShareWitness(bool Denied);
    private static bool ExactOwnedBytes(string path, byte[] expected)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
            return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != expected.Length) return false;
        byte[] read = new byte[expected.Length];
        file.ReadExactly(read);
        return file.ReadByte() == -1 && read.AsSpan().SequenceEqual(expected);
    }
    private static byte[] SyntheticX64Image()
    {
        const int pe = 128, optional = pe + 24, raw = 512, dir = optional + 112, section = optional + 240;
        byte[] b = new byte[2048];
        void W16(int index, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(index), value);
        void W32(int index, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(index), value);
        W16(0, 0x5a4d); W32(60, pe); W32(pe, 0x4550); W16(pe + 4, 0x8664); W16(pe + 6, 1);
        W16(pe + 20, 240); W16(pe + 22, 2); W16(optional, 0x20b); W32(optional + 60, raw);
        W32(dir - 4, 16); W32(section + 8, 1536); W32(section + 12, 0x1000); W32(section + 16, 1536); W32(section + 20, raw);
        W32(dir + 8, 0x1000); W32(dir + 12, 40); W32(raw + 12, 0x1100); W32(raw + 16, 0x1200);
        "vcruntime140_1.dll"u8.CopyTo(b.AsSpan(raw + 0x100));
        return b;
    }

    private static void Check(bool condition, string phase)
    {
        if (!condition) throw new InvalidOperationException("Next read-only witness failed: " + phase);
    }
}
