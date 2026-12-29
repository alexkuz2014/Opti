using System.IO.Compression;
using System.Text;
using Opti.Analysis;
using Opti.Fixes.Journal;
using Opti.Workflow.Dev;

namespace Opti.Tests;

public class DevBundleTests
{
    [Fact]
    public void Redact_HidesUserMachineAndMac()
    {
        var text = @"C:\Users\Ivan\Games, ПК IVAN-PC, MAC 00-1A-2B-3C-4D-5E и aa:bb:cc:dd:ee:ff, ivan";
        var r = DevBundle.Redact(text, "Ivan", "IVAN-PC");
        Assert.DoesNotContain("Ivan", r, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1A-2B", r);
        Assert.DoesNotContain("aa:bb", r);
        Assert.Contains(@"C:\Users\<user>\Games", r);
        Assert.Contains("<pc>", r);
    }

    [Fact]
    public void Redact_ShortNamesAreLeftAlone()
    {
        // Имя из одной-двух букв заменило бы половину текста
        Assert.Equal("a b ab", DevBundle.Redact("a b ab", "ab", "pc"));
    }

    [Fact]
    public void Bundle_ContainsAnalysisPlansAndRedactsExpectedFixtureFields()
    {
        using var temp = new BundleFixture();
        var profile = TestProfiles.Load("old-gaming-pc");
        profile.Label = Environment.MachineName;
        Directory.CreateDirectory(temp.Sources.LogsDir);
        File.WriteAllText(Path.Combine(temp.Sources.LogsDir, "local-fixture.log"), "synthetic log contents");
        DevBundle.Write(temp.Archive, new DevBundle.Input
        {
            AppVersion = "test",
            Reason = "тест",
            Analysis = SystemAnalyzer.FromProfile(profile),
            Journal = new InMemoryChangeJournal(),
            Probes = new Dictionary<string, string> { ["ipconfig"] = "Физический адрес: 00-1A-2B-3C-4D-5E" },
        }, temp.Sources);
        using var zip = ZipFile.OpenRead(temp.Archive);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        foreach (var n in new[] { "meta.txt", "analysis/profile.json", "analysis/findings.json", "analysis/findings.txt", "analysis/plans.json", "state/journal.json", "system/ipconfig.txt" })
            Assert.Contains(n, names);
        Assert.DoesNotContain("bundle-errors.txt", names);
        Assert.Contains("NET_TARGET_UNSTABLE", Read(zip, "analysis/findings.txt"));
        Assert.Contains("LowLatency", Read(zip, "analysis/plans.json"));
        Assert.Equal("synthetic log contents", Read(zip, "logs/local-fixture.log"));
        Assert.DoesNotContain("00-1A-2B", Read(zip, "system/ipconfig.txt"));
        if (Environment.MachineName.Length >= 3)
            Assert.All(zip.Entries.Where(e => e.FullName.EndsWith(".json") || e.FullName.EndsWith(".txt")),
                e => Assert.DoesNotContain(Environment.MachineName, Read(zip, e.FullName), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Bundle_WithoutAnalysisExplainsWhy()
    {
        using var temp = new BundleFixture();
        DevBundle.Write(temp.Archive, new DevBundle.Input { AppVersion = "test", Reason = "запуск" }, temp.Sources);
        using var zip = ZipFile.OpenRead(temp.Archive);
        Assert.NotNull(zip.GetEntry("analysis/README.txt"));
        Assert.NotNull(zip.GetEntry("system/README.txt"));
        Assert.False(File.Exists(temp.Archive + ".tmp"));
    }

    private const string Notice = "…(начало файла пропущено)…\n";

    [Theory]
    [InlineData("short", 8, "short", false)]
    [InlineData("exact", 5, "exact", false)]
    [InlineData("longer", 3, "ger", true)]
    [InlineData("AЖя", 4, "Жя", true)]
    [InlineData("", 8, "", false)]
    public void ReadTailUsesTheByteCapAndPreservesOrdinaryUtf8(string contents, int limit, string expected, bool truncated)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(contents));
        // The helper always uses the range relative to the file, not to the caller's current position.
        input.Position = input.Length;
        Assert.Equal((truncated ? Notice : "") + expected, DevBundle.ReadTail(input, limit));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    public void ReadTailPreservesExistingBomDetection(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        const string contents = "Жя, testo sintetico 🙂";
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(contents)];
        using var input = new MemoryStream(bytes);
        Assert.Equal(contents, DevBundle.ReadTail(input, bytes.Length));
    }

    [Theory]
    [InlineData(12, "earlier", false)]
    [InlineData(4, "lier", true)]
    public void ReadTailStopsAtCapturedEofIfLogGrowsDuringRead(int limit, string expected, bool truncated)
    {
        using var input = new FixtureStream("earlier", onFirstRead: file =>
        {
            long position = file.Position;
            file.Position = file.Length;
            file.Write("later-fixture-append"u8);
            file.Position = position;
        });

        Assert.Equal((truncated ? Notice : "") + expected, DevBundle.ReadTail(input, limit));
        Assert.Equal(1, input.LengthReads);
        Assert.Equal(Math.Min(7, limit), input.BytesRead);
    }

    [Fact]
    public void ReadTailContinuesAfterShortReadsIfAllCapturedBytesBecomeAvailable()
    {
        using var input = new FixtureStream("abcdefgh", chunkSize: 2);
        Assert.Equal(Notice + "defgh", DevBundle.ReadTail(input, 5));
        Assert.Equal(3, input.ReadCalls);
        Assert.Equal(5, input.BytesRead);
    }

    [Fact]
    public void ReadTailRejectsMissingBytesAfterSourceShortens()
    {
        using var input = new FixtureStream("abcdefgh", onFirstRead: file => file.SetLength(6));
        Assert.Throws<EndOfStreamException>(() => DevBundle.ReadTail(input, 4));
        Assert.Equal(1, input.LengthReads);
        Assert.Equal(2, input.BytesRead);
    }

    [Fact]
    public void ShortenedFileDoesNotBecomeAPartialArchiveMember()
    {
        using var temp = new BundleFixture();
        Directory.CreateDirectory(temp.Sources.LogsDir);
        string bad = Path.Combine(temp.Sources.LogsDir, "partial-fixture.log");
        string good = Path.Combine(temp.Sources.LogsDir, "complete-fixture.log");
        File.WriteAllText(bad, "enumeration marker only");
        File.WriteAllText(good, "sample log content");
        var sources = temp.Sources with
        {
            OpenRead = path => path == bad
                ? new FixtureStream("incomplete sample", onFirstRead: stream => stream.SetLength(4))
                : File.OpenRead(path),
        };

        DevBundle.Write(temp.Archive, new DevBundle.Input { AppVersion = "test", Reason = "fixture" }, sources);

        using var zip = ZipFile.OpenRead(temp.Archive);
        Assert.Null(zip.GetEntry("logs/partial-fixture.log"));
        Assert.Equal("sample log content", Read(zip, "logs/complete-fixture.log"));
        Assert.Contains("partial-fixture.log:", Read(zip, "bundle-errors.txt"));
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private sealed class BundleFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-dev-bundle-fixture-");
        public string Archive => Path.Combine(_root.FullName, "fixture.zip");
        public DevBundle.FileSources Sources => new(Path.Combine(_root.FullName, "sessions"),
            Path.Combine(_root.FullName, "data"), Path.Combine(_root.FullName, "logs"), Path.Combine(_root.FullName, "reports"));
        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class FixtureStream : Stream
    {
        private readonly MemoryStream _file = new();
        private readonly int _chunkSize;
        private readonly Action<MemoryStream>? _onFirstRead;

        public FixtureStream(string text, int chunkSize = int.MaxValue, Action<MemoryStream>? onFirstRead = null)
        {
            _file.Write(Encoding.UTF8.GetBytes(text));
            _file.Position = 0;
            _chunkSize = chunkSize;
            _onFirstRead = onFirstRead;
        }

        public int LengthReads { get; private set; }
        public int ReadCalls { get; private set; }
        public int BytesRead { get; private set; }

        public override long Length { get { LengthReads++; return _file.Length; } }
        public override long Position { get => _file.Position; set => _file.Position = value; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (++ReadCalls == 1) _onFirstRead?.Invoke(_file);
            int read = _file.Read(buffer[..Math.Min(buffer.Length, _chunkSize)]);
            BytesRead += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }

}

public sealed class DevProbePlanTests
{
    private static readonly string[] LocalProbes =
    [
        "powercfg-list", "powercfg-processor", "bcdedit", "netsh-wlan", "ipconfig", "netsh-tcp-global",
        "fsutil-trim", "registry-tuning", "netadapter", "netadapter-advanced", "netadapter-power",
        "hotfix", "video", "processes", "services", "defender", "startup-commands", "physical-disk",
        "systeminfo",
    ];

    [Fact]
    public void DefaultPlanOnlyListsLocalReadersEvenWithKnownGateway()
    {
        var plan = DevBundle.BuildProbePlan("192.0.2.1").ToArray();
        Assert.Equal(LocalProbes, plan.Select(p => p.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoLegacyNvidiaHelperEvenWithActiveNetworkOptIn(bool allow)
    {
        var plan = DevBundle.BuildProbePlan("192.0.2.1", allowActiveNetwork: allow).ToArray();
        Assert.DoesNotContain(plan, p => p.Name.Contains("nvidia-smi", StringComparison.OrdinalIgnoreCase)
            || p.Command.Contains("nvidia-smi", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OnlyTheExactArgumentAllowsActiveProbesForThisLaunch()
    {
        Assert.False(DevBundle.NetworkProbesRequested([]));
        Assert.False(DevBundle.NetworkProbesRequested(["--some-argument", "--dev-network-probes=true", "--DEV-NETWORK-PROBES"]));
        Assert.True(DevBundle.NetworkProbesRequested(["--dev-network-probes"]));
        Assert.False(DevBundle.NetworkProbesRequested([]));
    }

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("2001:0DB8:0:0::1", "2001:db8::1")]
    public void OptedInPlanKeepsLocalReadersAndUsesOnlyCanonicalGateway(string gateway, string literal)
    {
        bool allow = DevBundle.NetworkProbesRequested(["--dev-network-probes"]);
        var plan = DevBundle.BuildProbePlan(gateway, allowActiveNetwork: allow).ToArray();

        Assert.Equal(LocalProbes, plan.Take(LocalProbes.Length).Select(p => p.Name));
        Assert.Equal(new[] { "test-netconnection", "resolve-dns", "ping-internet", "ping-router", "tracert" },
            plan.Skip(LocalProbes.Length).Select(p => p.Name));
        Assert.Equal("ping -n 12 " + literal, Assert.Single(plan, p => p.Name == "ping-router").Command);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gateway.example.invalid")]
    [InlineData("192.000.002.001")]
    [InlineData("fe80::1%12")]
    [InlineData("127.0.0.1")]
    public void MissingOrAmbiguousGatewayOmitsOnlyGatewayProbe(string? gateway)
    {
        var plan = DevBundle.BuildProbePlan(gateway, allowActiveNetwork: true).ToArray();

        Assert.Equal(LocalProbes, plan.Take(LocalProbes.Length).Select(p => p.Name));
        Assert.Equal(new[] { "test-netconnection", "resolve-dns", "ping-internet", "tracert" },
            plan.Skip(LocalProbes.Length).Select(p => p.Name));
    }
}
