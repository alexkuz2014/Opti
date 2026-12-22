using System.Text.RegularExpressions;

namespace Opti.Tests;

/// <summary>Статические проверки WPF-хоста. Фокус в живом окне проверяется на Windows отдельно.</summary>
public class WindowsHostConsentTests
{
    private static string AppSource()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var app = Path.Combine(dir.FullName, "src", "Opti.App");
            if (Directory.Exists(app)) return app;
        }
        throw new DirectoryNotFoundException("Не найдены исходники Opti.App.");
    }

    [Fact]
    public void Confirm_DefaultIsNo_OnlyExplicitYesAccepts()
    {
        string text = File.ReadAllText(Path.Combine(AppSource(), "Services", "WindowsAppServices.cs"));
        int start = text.IndexOf("public Task<bool> ConfirmAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string body = text.Substring(start, text.IndexOf(';', start) - start);
        Assert.Matches(@"MessageBoxButton\.YesNo,\s*MessageBoxImage\.Question,\s*MessageBoxResult\.No\)\s*==\s*MessageBoxResult\.Yes\)$", body);
    }

    [Fact]
    public void HiddenSmoke_ReturnsBeforeBackends_AndChecksAllPages()
    {
        string app = AppSource();
        string text = File.ReadAllText(Path.Combine(app, "App.xaml.cs"));
        int smoke = text.IndexOf("e.Args[0] == \"--smoke-ui\"", StringComparison.Ordinal);
        int backend = text.IndexOf("_guiInstance = GuiInstanceGuard.TryOpen", StringComparison.Ordinal);
        Assert.True(smoke >= 0 && backend > smoke);
        Assert.Matches(@"Shutdown\(e.Args.Length == 1 \? SmokeUi\(\) : 2\);\s*return;", text[smoke..backend]);
        int start = text.IndexOf("private static int SmokeUi()", StringComparison.Ordinal);
        Assert.True(start > backend);
        var pages = Directory.EnumerateFiles(Path.Combine(app, "Views"), "*View.xaml")
            .Select(f => Path.GetFileNameWithoutExtension(f)).Order().ToArray();
        var loaded = Regex.Matches(text[start..], @"Layout\(new Views\.(\w+View)\(\), viewport\)")
            .Select(m => m.Groups[1].Value).Order().ToArray();
        Assert.NotEmpty(pages);
        Assert.Equal(pages, loaded);
    }
}
