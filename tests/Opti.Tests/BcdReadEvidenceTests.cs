using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Native;

namespace Opti.Tests;

public sealed class BcdReadEvidenceTests
{
    // Только синтетический вывод, без создания WindowsBcdBackend и без запуска процессов.
    private const string English = """
        Windows Boot Loader
        -------------------
        identifier              {current}
        device                  partition=C:
        path                    \Windows\system32\winload.efi
        description             Windows 11
        """;
    private const string Russian = """
        Загрузка Windows
        -------------------
        идентификатор           {current}
        device                  partition=C:
        description             Windows 11
        """;
    private const string Target = "useplatformclock";
    private const string Present = "useplatformclock        Yes";

    private static StateValue Read(string output, string entry = "{current}", string element = Target,
        int exit = 0, string error = "") =>
        BcdReadEvidence.Parse(new ProcessResult(exit, output, error), entry, element);

    [Theory]
    [InlineData(English, "Yes", "Yes")]
    [InlineData(Russian, "Да", "Yes")]
    [InlineData(Russian, "Нет", "No")]
    public void SupportedSingleSectionRetainsNormalizedValueAndDistinctAbsence(
        string section, string reported, string expected)
    {
        var output = "\r\n" + section.ReplaceLineEndings("\r\n") + "\r\n" +
            Target + "        " + reported + "\r\n\r\n";
        Assert.Equal(StateValue.Str(expected), Read(output));
        Assert.Equal(StateValue.Missing, Read(output, element: "useplatformtick"));
        Assert.Equal(StateValue.Missing, Read(section));
    }

    [Fact]
    public void NonBooleanValueIsNotInferredFromASimilarNameOrDescription()
    {
        var output = English.Replace("Windows 11", "Windows 11 numproc") + "\nmaxmem                  8192";
        Assert.Equal(StateValue.Str("8192"), Read(output, element: "maxmem"));
        Assert.Equal(StateValue.Missing, Read(output, element: "numproc"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n  ")]
    [InlineData("Access denied")]
    [InlineData("identifier              {current}")]
    [InlineData("Windows Boot Loader\n-------------------\nidentifier              {current}")]
    [InlineData(Present)]
    public void ExitZeroWithNoRecognizableSnapshotIsUnreadable(string output) =>
        Assert.Throws<BcdBackendFailureException>(() => Read(output));

    [Theory]
    [InlineData("title")]
    [InlineData("separator")]
    [InlineData("identity")]
    [InlineData("entry")]
    [InlineData("device")]
    [InlineData("description")]
    [InlineData("decoding")]
    [InlineData("second-entry")]
    [InlineData("same-section-twice")]
    public void CannotTakeEvidenceFromAnUnrelatedOrIncompleteSection(string fault)
    {
        var output = fault switch
        {
            "title" => English.Replace("Windows Boot Loader", "Unknown"),
            "separator" => English.Replace("-------------------", ""),
            "identity" => English.Replace("identifier", "description"),
            "entry" => English.Replace("{current}", "{default}"),
            "device" => English.Replace("device", "other"),
            "description" => English[..English.IndexOf("description", StringComparison.Ordinal)],
            "decoding" => English.Replace("Windows 11", "Windows \uFFFD"),
            "second-entry" => English + "\nidentifier              {default}",
            _ => English + "\n\n" + English,
        };
        Assert.Throws<BcdBackendFailureException>(() => Read(output));
        Assert.Throws<BcdBackendFailureException>(() => Read(output + "\n" + Present));
    }

    [Theory]
    [InlineData("useplatformclock")]
    [InlineData("useplatformclock       ")]
    [InlineData("useplatformclock Yes")]
    [InlineData(" useplatformclock       Yes")]
    [InlineData("useplatformclock       Yes\nuseplatformclock       No")]
    [InlineData("useplatformclock       Yes\nuseplatformclock       Yes")]
    [InlineData("useplatformclock       Yes\nIncomplete")]
    public void AmbiguousOrUnreadableRowsCannotBecomeAbsenceOrACreditedValue(string rows) =>
        Assert.Throws<BcdBackendFailureException>(() => Read(English + "\n" + rows));

    [Fact]
    public void ConflictingSignalsAndInvalidLookupRemainUnavailable()
    {
        var output = English + "\n" + Present;
        var rejected = Assert.Throws<BcdBackendFailureException>(() => Read(output, exit: 1));
        Assert.Equal(BcdFailureReason.NonzeroExit, rejected.Reason); // not a guessed access denial
        Assert.Equal(1, rejected.ProcessExitCode);
        var ex = Assert.Throws<BcdBackendFailureException>(() => Read(output, error: "unavailable"));
        Assert.Equal(BcdFailureReason.OutputUnusable, ex.Reason);
        Assert.Equal(0, ex.ProcessExitCode);
        Assert.DoesNotContain("Windows 11", ex.Message);
        Assert.DoesNotContain("unavailable", ex.Message);
        Assert.Equal(BcdFailureReason.InvalidRequest, Assert.Throws<BcdBackendFailureException>(() => Read(output, entry: "{default}")).Reason);
        Assert.Equal(BcdFailureReason.InvalidRequest, Assert.Throws<BcdBackendFailureException>(() => Read(output, element: "")).Reason);
        Assert.Equal(BcdFailureReason.SnapshotUnrecognized, Assert.Throws<BcdBackendFailureException>(() => Read(output.Replace("Windows Boot Loader", "Unrecognized header"))).Reason);
        Assert.Null(Assert.Throws<BcdBackendFailureException>(() => Read(output, exit: int.MinValue)).ProcessExitCode);
        Assert.Null(Assert.Throws<BcdBackendFailureException>(() => Read(output, exit: 65536)).ProcessExitCode);
    }
}
