using System.Text.RegularExpressions;
using Xunit;

namespace WinDFIR.Tests;

/// <summary>
/// Unit tests never load XAML, so a <c>{StaticResource X}</c> whose key exists only in another view compiles
/// fine and crashes the app at startup (this happened with TimeZoneDisplayConverter in DetectionsView). Each key
/// must be declared in the same file or in App.xaml.
/// </summary>
public class XamlStaticResourceTests
{
    private static readonly Regex Reference = new(@"\{StaticResource\s+([\w.]+)\s*\}", RegexOptions.Compiled);
    private static readonly Regex Declaration = new(@"x:Key=""([\w.]+)""", RegexOptions.Compiled);

    private static string UiDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "WinDFIR.UI");
            if (File.Exists(Path.Combine(candidate, "App.xaml")))
                return candidate;
        }
        throw new DirectoryNotFoundException("WinDFIR.UI source folder not found above the test output folder.");
    }

    private static HashSet<string> Keys(string xaml) =>
        Declaration.Matches(xaml).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryStaticResource_IsDeclaredInTheSameFileOrApp()
    {
        var ui = UiDirectory();
        var appKeys = Keys(File.ReadAllText(Path.Combine(ui, "App.xaml")));
        var files = Directory.GetFiles(Path.Combine(ui, "Views"), "*.xaml")
            .Append(Path.Combine(ui, "MainWindow.xaml"));

        var missing = new List<string>();
        foreach (var file in files)
        {
            var xaml = File.ReadAllText(file);
            var local = Keys(xaml);
            missing.AddRange(Reference.Matches(xaml)
                .Select(m => m.Groups[1].Value)
                .Where(key => !local.Contains(key) && !appKeys.Contains(key))
                .Distinct()
                .Select(key => $"{Path.GetFileName(file)}: {key}"));
        }

        Assert.True(missing.Count == 0, "Undeclared StaticResource keys:\n" + string.Join("\n", missing));
    }
}
