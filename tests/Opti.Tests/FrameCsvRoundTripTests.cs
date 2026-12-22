using System.Globalization;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class FrameCsvRoundTripTests
{
    private static MeasurementRun Run(params double[] values) => new()
    {
        Label = "private-run", Source = "ETW",
        Conditions = new() { ProcessName = "private-game", OnAcPower = true },
        FrameTimesMs = values.ToList(),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RawIntervals_RoundTripIncludingUnselectedRunsAndKeepTheirOriginalIndices(bool ab)
    {
        var dir = Directory.CreateTempSubdirectory("opti-frame-csv-");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            comma.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = comma;
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10);
            var main = new MainViewModel(services);
            var run = Run(Enumerable.Repeat(1000d / 60, 300).ToArray());
            run.FrameTimesMs[0] = 0.0004; // Старый формат превращал ненулевой интервал в 0 мс.
            Assert.True(run.IsReliable);
            List<MeasurementRun> before = [run, Run(), Run(16.0001, 16.0002)];
            List<MeasurementRun> after = [Run(10, Math.BitIncrement(10), 1d / 3, 0.00001)];
            var session = new TuneSession { Before = before, After = after };
            CompareViewModel page;
            if (ab)
            {
                var record = new AbTestRecord { FixId = "example", RunsA = before, RunsB = after };
                session.AbTests.Add(record);
                session.Before = [Run(99)];
                session.After = [Run(88)];
                page = CompareViewModel.ForAb(main, session, record, new Comparer { BootstrapIterations = 5 }.Compare(before, after));
            }
            else page = CompareViewModel.ForSession(main, session);

            page.ExportCsvCommand.Execute(null);

            var path = Assert.Single(Directory.GetFiles(services.ReportsDir, "*.csv"));
            using var rows = File.OpenText(path);
            Assert.Equal("set,run,frame,frametime_ms", rows.ReadLine());
            foreach (var (set, runs) in new[] { (ab ? "A" : "before", before), (ab ? "B" : "after", after) })
                for (int r = 0; r < runs.Count; r++)
                    for (int f = 0; f < runs[r].FrameTimesMs.Count; f++)
                    {
                        var fields = rows.ReadLine()!.Split(',');
                        Assert.Equal(4, fields.Length);
                        Assert.Equal(set, fields[0]);
                        Assert.Equal(r + 1, int.Parse(fields[1], CultureInfo.InvariantCulture));
                        Assert.Equal(f, int.Parse(fields[2], CultureInfo.InvariantCulture));
                        var ms = double.Parse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture);
                        Assert.Equal(runs[r].FrameTimesMs[f], ms);
                    }
            Assert.Null(rows.ReadLine());
            Assert.Empty(services.Opened);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            dir.Delete(recursive: true);
        }
    }
}
