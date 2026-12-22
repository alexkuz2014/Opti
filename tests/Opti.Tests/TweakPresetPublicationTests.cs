using System.Text.Json;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class TweakPresetPublicationTests : IStateBackend, IDisposable
{
    private const string Old = """["SHOW_HIDDEN_FILES"]""";
    private const string Other = """["SHOW_HIDDEN_FILES","NO_AD_ID"]""";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-private-preset-");
    private string Folder => Path.Combine(_root.FullName, "presets");
    private string Preset => Path.Combine(Folder, "opti-tweaks.json");
    private readonly MainViewModel _main;
    private readonly InMemoryBackend _live = new(ChangeType.Registry);
    private Action? _onRead;

    public TweakPresetPublicationTests()
    {
        var setting = Assert.Single(TweakCatalog.Find("NO_AD_ID")!.Values);
        _live.Seed(Targets.Reg(setting.Key, setting.Name), StateValue.DWord(0));
        var svc = new ViewModelTests.FakeServices(_root.FullName, "desktop-rtx", _ => 8, new BackendRegistry([this]));
        _main = new MainViewModel(svc);
        _main.Navigate(_main.Tweaks);
        _main.Tweaks.ConfigPath = Preset;
        _main.Tweaks.Search = "no-matching-search";
    }

    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        var action = _onRead;
        _onRead = null;
        action?.Invoke();
        return _live.Read(target);
    }
    void IStateBackend.Write(string target, StateValue value) => _live.Write(target, value);

    public void Dispose() => _root.Delete(true);

    private void Save()
    {
        _main.Tweaks.ExportConfigCommand.Execute(null);
        Assert.Empty(_live.Writes);
        Assert.Empty(_main.Services.Journal.GetAll());
    }

    private void Published()
    {
        Assert.Equal(Palette.Accent, _main.ToastColor);
        Assert.Contains("Набор сохранён (1)", _main.Toast);
        Assert.Contains(Preset, _main.Toast);
        Assert.Contains("не резервная копия", _main.Toast);
        using var stream = File.OpenRead(Preset);
        Assert.Equal("NO_AD_ID", Assert.Single(JsonSerializer.Deserialize<string[]>(stream)!));
    }

    private void Rejected()
    {
        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Не удалось сохранить набор", _main.Toast);
        Assert.DoesNotContain(_root.FullName, _main.Toast);
        Assert.DoesNotContain("opti-tweaks.json", _main.Toast);
        Assert.Equal(Preset, Assert.Single(Directory.GetFileSystemEntries(Folder)));
    }

    [Fact]
    public void FirstSavePublishesJustTheDisclosedFileEvenWhenSearchHidesTheEnabledId()
    {
        Directory.CreateDirectory(Folder);
        Assert.True(_main.Tweaks.NothingFound);
        Save();
        Published();
        Assert.Equal(Preset, Assert.Single(Directory.GetFileSystemEntries(Folder)));
    }

    [Fact]
    public void ReplacementKeepsAnExistingReaderOnTheCompleteOldFileAndLeavesOtherStagingAlone()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Preset, Old);
        File.WriteAllText(Preset + ".tmp", Other);
        using var previous = File.Open(Preset, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Save();

        using var reader = new StreamReader(previous);
        Assert.Equal(Old, reader.ReadToEnd());
        Published();
        Assert.Equal(Other, File.ReadAllText(Preset + ".tmp"));
        Assert.Equal(2, Directory.GetFileSystemEntries(Folder).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEditOrNewFileDuringSelectionReviewIsNotOverwritten(bool existing)
    {
        Directory.CreateDirectory(Folder);
        if (existing) File.WriteAllText(Preset, Old);
        _onRead = () => File.WriteAllText(Preset, Other);
        Save();

        Rejected();
        Assert.Equal(Other, File.ReadAllText(Preset));
    }

    [Fact]
    public void FailureAtWriteAccessProbeLeavesPreviousBytesAndNoStage()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Preset, Old);
        using (File.Open(Preset, FileMode.Open, FileAccess.Read, FileShare.None)) Save();

        Rejected();
        Assert.Equal(Old, File.ReadAllText(Preset));
    }

    [Fact]
    public void WritableFolderDoesNotGrantOverwriteOfReadOnlyPreset()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Preset, Old);
        var flags = File.GetAttributes(Preset);
        File.SetAttributes(Preset, flags | FileAttributes.ReadOnly);
        try
        {
            Save();
            Rejected();
            Assert.Equal(Old, File.ReadAllText(Preset));
            Assert.True(File.GetAttributes(Preset).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(Preset, flags); }
    }

    [Fact]
    public void DirectoryAtPresetPathRemainsUntouched()
    {
        Directory.CreateDirectory(Preset);
        Save();
        Rejected();
        Assert.Empty(Directory.GetFileSystemEntries(Preset));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedFileOrFolderCannotRedirectPublication(bool folderLink)
    {
        var sibling = _root.CreateSubdirectory("sibling").FullName;
        var original = Path.Combine(sibling, Path.GetFileName(Preset));
        File.WriteAllText(original, Old);
        if (folderLink) Directory.CreateSymbolicLink(Folder, sibling);
        else
        {
            Directory.CreateDirectory(Folder);
            File.CreateSymbolicLink(Preset, original);
        }
        Save();

        Rejected();
        Assert.True(File.GetAttributes(folderLink ? Folder : Preset).HasFlag(FileAttributes.ReparsePoint));
        Assert.Single(Directory.GetFileSystemEntries(sibling));
        Assert.Equal(Old, File.ReadAllText(original));
    }

    [Fact]
    public void IncompleteSelectionStillStopsBeforePublication()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Preset, Old);
        _onRead = () => throw new UnauthorizedAccessException("private-setting");
        Save();

        Assert.Equal(Palette.Bad, _main.ToastColor);
        Assert.Contains("Набор не сохранён", _main.Toast);
        Assert.DoesNotContain("private-setting", _main.Toast);
        Assert.Equal(Old, File.ReadAllText(Preset));
        Assert.Equal(Preset, Assert.Single(Directory.GetFileSystemEntries(Folder)));
    }
}
