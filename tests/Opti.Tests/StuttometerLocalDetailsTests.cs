using System.Net;
using System.Text;
using System.Text.Json;
using Opti.Workflow.Stutter;

namespace Opti.Tests;

public sealed class StuttometerLocalDetailsTests
{
    internal static async Task<StuttometerImportSummary> Read(string rows, string version = "\"tool_version\":\"0.16.2\",")
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"session_schema\":\"1.1\"," + version + "\"reports\":[" + rows + "]}"));
        var result = await StuttometerSessionImport.ReadAsync(stream);
        Assert.Equal(StuttometerImportStatus.Success, result.Status);
        return Assert.IsType<StuttometerImportSummary>(result.Summary);
    }

    private static string Frame(string name) =>
        JsonSerializer.Serialize(new { trigger = new { source = "DXGI_PRESENT_STUTTER", target_process = name } });

    [Fact]
    public async Task FrameGroupsAudioAndUnknownAreSeparateAndOnlyAnExplicitNameMayBeFocused()
    {
        const string rows = """
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"GTA5.exe","target_pid":123,"duration_ms":42},
                "diagnoses":[{"rank":2,"hypothesis":"thermal_throttle"},{"rank":1,"hypothesis":"gpu_pipeline_stall"}],
                "attribution":{"process":"NotTheTarget.exe"},"timestamp_utc":"2026-01-02T03:04:05Z"},
            {"trigger":{"target_process":"gta5.EXE","source":"DXGI_PRESENT_STUTTER","duration_ms":31},
                "diagnoses":[{"hypothesis":"dpc_isr_spike","rank":1}]},
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"ExampleHelper.exe","duration_ms":99},
                "diagnoses":[{"rank":1,"hypothesis":"unrecognized"}]},
            {"trigger":{"source":"AUDIO_GLITCH","target_process":"GTA5.exe","audio_origin_pid":123,"glitch_count":2}},
            {"trigger":{"source":"AUDIO_GLITCH","glitch_count":1},"timestamp_utc":"2026-01-02T03:04:08.500Z"}
            """;
        var s = await Read(rows);
        var d = Assert.IsType<StuttometerLocalDetailBreakdown>(s.LocalDetails);
        Assert.Equal(5,d.DetailCount);
        Assert.Equal(3,d.FrameLikeReports);
        Assert.Equal(2,d.AudioReports);
        Assert.Equal(0,d.OtherOrUnrecognizedReports);
        Assert.Equal(3,d.NamedFrameReports);
        Assert.Equal(3L,d.SumReportedGlitchCount);
        Assert.Equal(2,d.AudioRowsWithKnownGlitchCount);
        Assert.Equal(2,d.DetailTimestampsKnown);
        Assert.Equal(3.5,d.ObservedDetailSpanSeconds);
        Assert.Equal(StuttometerSuggestedFocus.UniqueKnownName,d.SuggestedFocus);
        Assert.Equal(1,d.SuggestedOrdinal);
        Assert.False(d.IsVerifiedTarget);
        Assert.Null(s.FramesPerSecond);
        var game=d.Rows[0];
        Assert.Equal(2,game.FrameLikeCount);
        Assert.Equal(2,game.KnownGapCount);
        Assert.Equal(42,game.MaxReportedGapMs);
        Assert.Contains(game.Hypotheses,x=>x.Category==StuttometerReportedCategory.DpcIsrSpike && x.Count==1);
        Assert.Contains(game.Hypotheses,x=>x.Category==StuttometerReportedCategory.GpuPipelineStall && x.Count==1);
        Assert.Equal(1,d.Rows[1].UnknownHypothesisCount);
        Assert.DoesNotContain("NotTheTarget",StuttometerDetailPresentation.LocalOverview(d));
        Assert.Contains("GTA5.exe",StuttometerDetailPresentation.LocalOverview(d));
        foreach (var exported in new[] {JsonSerializer.Serialize(s), JsonSerializer.Serialize(d), game.ToString(), StuttometerDetailPresentation.BuildRedactedHtml(s,1)})
        {
            Assert.DoesNotContain("GTA5.exe",exported,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ExampleHelper.exe",exported);
            Assert.DoesNotContain("NotTheTarget",exported);
            Assert.DoesNotContain("target_pid",exported);
        }
        string html=WebUtility.HtmlDecode(StuttometerDetailPresentation.BuildRedactedHtml(s,1));
        Assert.Contains("Процесс 1 (выбран вручную)",html);
        Assert.Contains("FPS неизвестен",html);
        Assert.Contains("Аудио: 2 отдельных",html);
        Assert.Contains("микшер OBS",html);
        Assert.DoesNotContain("<script",html);
        Assert.DoesNotContain("https://",html);
        Assert.DoesNotContain("src=",html);
    }

    [Fact]
    public async Task AudioRetainedReasonAndHypothesesRemainSeparateFromFrameRowsAndDriverIdentity()
    {
        const string rows = """
            {"trigger":{"source":"AUDIO_GLITCH","reason":"AUDIO_BUFFER_UNDERRUN","glitch_count":2,"target_process":"PrivateAudio.exe","audio_origin_pid":42},
             "diagnoses":[{"rank":1,"hypothesis":"dpc_isr_spike","evidence":[{"driver_module":"PRIVATE_DRIVER.sys","duration_us":1000}]}]},
            {"trigger":{"source":"AUDIO_GLITCH","reason":"AUDIO_BUFFER_UNDERRUN","glitch_count":1},
             "diagnoses":[{"rank":1,"hypothesis":"dpc_isr_spike"}]},
            {"trigger":{"source":"AUDIO_GLITCH","reason":"AUDIO_BUFFER_UNDERRUN","glitch_count":3},
             "diagnoses":[{"rank":1,"hypothesis":"insufficient_evidence"}]},
            {"trigger":{"source":"AUDIO_GLITCH","reason":"AUDIO_BUFFER_UNDERRUN","reason":"PRIVATE_REASON"},
             "diagnoses":[{"rank":1,"hypothesis":"dpc_isr_spike"},{"rank":1,"hypothesis":"gpu_pipeline_stall"}]},
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","reason":"AUDIO_BUFFER_UNDERRUN","target_process":"ExampleTool.exe","duration_ms":22},
             "diagnoses":[{"rank":1,"hypothesis":"dpc_isr_spike"}]}
            """;
        var summary = await Read(rows);
        var d = Assert.IsType<StuttometerLocalDetailBreakdown>(summary.LocalDetails);
        Assert.Equal(4, d.AudioReports);
        Assert.Equal(1, d.FrameLikeReports);
        Assert.Equal(6L, d.SumReportedGlitchCount);
        var audio = Assert.IsType<StuttometerAudioDetailEvidence>(d.AudioEvidence);
        Assert.Equal(3, audio.BufferUnderrunRows);
        Assert.Equal(1, audio.OtherOrUnknownReasonRows);
        Assert.Equal(1, audio.UnknownHypothesisRows);
        Assert.Equal(2L, audio.RankOneHypotheses.Single(row => row.Category == StuttometerReportedCategory.DpcIsrSpike).Count);
        Assert.Equal(1L, audio.RankOneHypotheses.Single(row => row.Category == StuttometerReportedCategory.InsufficientEvidence).Count);
        Assert.Single(d.Rows);
        Assert.False(d.IsVerifiedTarget);
        Assert.Null(summary.FramesPerSecond);
        var html = WebUtility.HtmlDecode(StuttometerDetailPresentation.BuildRedactedHtml(summary, null));
        Assert.Contains("(AUDIO_BUFFER_UNDERRUN) 3", html);
        Assert.Contains("DPC/ISR: 2", html);
        Assert.Contains("не измеренный виновный драйвер", html);
        Assert.Contains("параметрах звука Windows", html);
        Assert.Contains("Драйверы → Звук", html);
        Assert.Contains("длительностей DPC/ISR", html);
        Assert.DoesNotContain("PRIVATE_DRIVER.sys", html);
        Assert.DoesNotContain("PRIVATE_REASON", html);
        Assert.DoesNotContain("PrivateAudio.exe", html);
        Assert.DoesNotContain("PRIVATE_DRIVER", JsonSerializer.Serialize(d));
        var forged = d with { AudioEvidence = audio with { BufferUnderrunRows = 5 } };
        Assert.Throws<InvalidDataException>(() => StuttometerDetailPresentation.BuildRedactedHtml(summary with { LocalDetails = forged }, null));
    }

    [Fact]
    public async Task BadPartialFieldsAndDuplicateTopLabelsDoNotCreateKnownEvidence()
    {
        const string rows = """
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"C:\\private\\secret.exe","duration_ms":7}},
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"GTA5.exe","duration_ms":-1},
             "diagnoses":[{"rank":1,"hypothesis":"dpc_isr_spike"},{"rank":1,"hypothesis":"gpu_pipeline_stall"}]},
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","target_process":"GTA5.exe","duration_ms":7,"duration_ms":11}},
            {"trigger":{"source":"DXGI_PRESENT_STUTTER","source":"AUDIO_GLITCH","glitch_count":1}},
            {"trigger":{"source":"AUDIO_GLITCH","glitch_count":-17}}
            """;
        var s = await Read(rows);
        var d=s.LocalDetails!;
        Assert.Equal(3,d.FrameLikeReports);
        Assert.Equal(1,d.UnattributedFrameReports);
        Assert.Equal(1,d.OtherOrUnrecognizedReports);
        Assert.Equal(1,d.AudioReports);
        Assert.Null(d.SumReportedGlitchCount);
        Assert.Equal(StuttometerSuggestedFocus.AmbiguousOrIncomplete,d.SuggestedFocus);
        Assert.Null(d.SuggestedOrdinal);
        var row=Assert.Single(d.Rows);
        Assert.Equal(2,row.FrameLikeCount);
        Assert.Equal(0,row.KnownGapCount);
        Assert.Null(row.MaxReportedGapMs);
        Assert.Empty(row.Hypotheses);
        Assert.Equal(2,row.UnknownHypothesisCount);
        Assert.DoesNotContain("private",StuttometerDetailPresentation.LocalOverview(d));
    }

    [Fact]
    public async Task MultipleKnownGamesAndBoundedRowsDoNotProvideASuggestion()
    {
        var multi = (await Read(Frame("GTA5.exe")+","+Frame("cs2.exe"))).LocalDetails!;
        Assert.Equal(StuttometerSuggestedFocus.AmbiguousOrIncomplete,multi.SuggestedFocus);
        Assert.Null(multi.SuggestedOrdinal);
        var bounded = (await Read(string.Join(",",Enumerable.Range(0,34).Select(i=>Frame($"Fake{i}.exe"))))).LocalDetails!;
        Assert.Equal(32,bounded.Rows.Count);
        Assert.Equal(2,bounded.OmittedFrameReports);
        Assert.Equal(34,bounded.FrameLikeReports);
        Assert.Equal(StuttometerSuggestedFocus.AmbiguousOrIncomplete,bounded.SuggestedFocus);
    }

    [Fact]
    public async Task UnknownSourceMayHideFrameRowsAndPreventsEvenANameSuggestion()
    {
        var summary=await Read(Frame("GTA5.exe") + "," + """{"trigger":{"source":"OTHER","target_process":"ExampleGame.exe"}}""");
        var d=summary.LocalDetails!;
        Assert.Equal(1,d.FrameLikeReports);
        Assert.Equal(1,d.OtherOrUnrecognizedReports);
        Assert.Single(d.Rows);
        Assert.Equal(StuttometerSuggestedFocus.AmbiguousOrIncomplete,d.SuggestedFocus);
        Assert.Null(d.SuggestedOrdinal);
        Assert.False(d.IsVerifiedTarget);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"tool_version\":\"9.9.9\",")]
    public async Task UnverifiedToolDoesNotProjectDetailSemantics(string version)
    {
        Assert.Null((await Read(Frame("GTA5.exe"),version)).LocalDetails);
    }
}
