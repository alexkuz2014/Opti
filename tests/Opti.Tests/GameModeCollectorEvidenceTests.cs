using Opti.Native;
using Opti.Fixes.Backends;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

/// <summary>Portable decoder and finding/plan contracts, no registry reads/writes or native proof.</summary>
public sealed class GameModeCollectorEvidenceTests
{
    [Theory]
    [InlineData(0, 4u, 4u, 0u, false)]
    [InlineData(0, 4u, 4u, 1u, true)]
    [InlineData(0, 4u, 4u, 2u, null)]
    [InlineData(0, 4u, 4u, uint.MaxValue, null)]
    [InlineData(0, 1u, 4u, 0u, null)] // REG_SZ
    [InlineData(0, 3u, 4u, 0u, null)] // REG_BINARY, not DWORD
    [InlineData(0, 5u, 4u, 0u, null)] // REG_DWORD_BIG_ENDIAN
    [InlineData(0, 11u, 4u, 0u, null)] // REG_QWORD
    [InlineData(0, 4u, 0u, 0u, null)]
    [InlineData(0, 4u, 3u, 1u, null)]
    [InlineData(0, 4u, 8u, 0u, null)]
    [InlineData(2, 4u, 4u, 0u, null)] // ERROR_FILE_NOT_FOUND
    [InlineData(5, 4u, 4u, 0u, null)] // ERROR_ACCESS_DENIED
    [InlineData(234, 4u, 4u, 0u, null)] // ERROR_MORE_DATA
    [InlineData(1630, 4u, 4u, 0u, null)] // ERROR_UNSUPPORTED_TYPE
    public void OnlyExactSuccessfulDwordChoicesAreSavedEvidence(int status, uint type, uint bytes, uint value, bool? expected)
    {
        var observation = WindowsGameModePreferenceNative.Decode(status, type, bytes, value);
        var observed = observation.Enabled;
        Assert.Equal(expected, observed);
#pragma warning disable CA1416 // Pure backend result conversion; no registry access.
        if (status == 0 && type == 4 && bytes == 4)
        {
            Assert.Equal(GameModePreferenceKind.ExactDword, observation.Kind);
            Assert.Equal(StateValue.DWord(value), WindowsRegistryBackend.ConfirmGameModePreference(observation));
        }
        else if (status == 2)
        {
            Assert.Equal(GameModePreferenceKind.ExactMissing, observation.Kind);
            Assert.Equal(StateValue.Missing, WindowsRegistryBackend.ConfirmGameModePreference(observation));
        }
        else
        {
            Assert.Equal(GameModePreferenceKind.Unknown, observation.Kind);
            Assert.Throws<InvalidDataException>(() => WindowsRegistryBackend.ConfirmGameModePreference(observation));
        }
#pragma warning restore CA1416
        var profile = TestProfiles.Load("desktop-rtx");
        // Replace prior saved value. Unknown must not mean enabled or retain a previous observation.
        profile.Graphics.GameModeEnabled = observed;
        var findings = TestProfiles.Findings(profile);
        Assert.Equal(expected == false, findings.Any(f => f.Id == "GAME_MODE_OFF"));
        var fix = new GameModeOnFix();
        Assert.Equal(expected == false, fix.IsApplicable(profile));
        Assert.Equal(expected == true, fix.IsAlreadyApplied(profile));
        var plan = new StrategyEngine(FixCatalog.All()).Build(profile, findings, UserGoal.MaxFps);
        if (expected is not false)
            Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.GameModeOn);
    }

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar", "AUTOGAMEMODEENABLED", true)]
    [InlineData(@"hkcu\software\microsoft\gamebar", "autogamemodeenabled", true)]
    [InlineData(@"HKLM\Software\Microsoft\GameBar", "AutoGameModeEnabled", false)]
    [InlineData(@"HKCU\Software\Microsoft\GameBar\Other", "AutoGameModeEnabled", false)]
    [InlineData(@"HKCU\Software\Microsoft\GameBar", "AllowAutoGameMode", false)]
    [InlineData(@"HKCU\Software\Microsoft\GameBar", "GameDVR_Enabled", false)]
    [InlineData(@"HKCU\Software\Microsoft\GameBar2", "AutoGameModeEnabled", false)]
    public void OnlyTheExactGameModeValueUsesTheSharedReader(string key, string name, bool expected)
    {
#pragma warning disable CA1416 // Pure target comparison; no registry access.
        Assert.Equal(expected, WindowsRegistryBackend.IsGameModePreferenceTarget(key, name));
        Assert.Equal(!expected, WindowsRegistryBackend.MayCreateValueParent(key, name));
#pragma warning restore CA1416
    }

    [Fact]
    public void MissingParentUnavailabilityIsNotTheNamedValueMissingResult()
    {
        var unavailable = default(GameModePreferenceObservation);
        Assert.Equal(GameModePreferenceKind.Unknown, unavailable.Kind);
        Assert.Null(unavailable.Enabled);
#pragma warning disable CA1416
        Assert.Throws<InvalidDataException>(() => WindowsRegistryBackend.ConfirmGameModePreference(unavailable));
#pragma warning restore CA1416
    }

    [Fact]
    public void LegacyRestoreDestinationsRequireExactlyVerifiableDwordOrAbsentState()
    {
#pragma warning disable CA1416 // Pure write precondition only: never invoke Write on real registry.
        foreach (var destination in new[] { StateValue.DWord(0), StateValue.DWord(1), StateValue.DWord(2), StateValue.DWord(uint.MaxValue), StateValue.Missing })
            WindowsRegistryBackend.ValidateGameModeDestination(destination);
        foreach (var opaque in new[] { StateValue.Str("0"), new StateValue(true, "QWord", "1"), new StateValue(true, "DWord", null),
                     new StateValue(true, "DWord", "01"), new StateValue(true, "DWord", "-1"), new StateValue(true, "DWord", "4294967296"),
                     new StateValue(false, "String", "0") })
            Assert.Throws<InvalidDataException>(() => WindowsRegistryBackend.ValidateGameModeDestination(opaque));
#pragma warning restore CA1416
    }
}
