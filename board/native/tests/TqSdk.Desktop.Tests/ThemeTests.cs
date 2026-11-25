using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Media;
using TqSdk.Chart.Core;
using Xunit;

namespace TqSdk.Desktop.Tests;

public sealed class ThemeTests
{
    [Fact]
    public void DarkChartUsesCyanDownColorAndHollowUpColor()
    {
        AppTheme.SetLight(false);

        Assert.Equal(0xFFF6465Du, AppTheme.Chart.Up.ToArgb());
        Assert.Equal(0xFF00F1F1u, AppTheme.Chart.Down.ToArgb());
    }

    [Fact]
    public void LightChartUsesReadableTealAndRed()
    {
        AppTheme.SetLight(true);
        try
        {
            Assert.Equal(0xFFD92D45u, AppTheme.Chart.Up.ToArgb());
            Assert.Equal(0xFF009E9Eu, AppTheme.Chart.Down.ToArgb());
            Assert.Equal(0xFFF6F8FBu, AppTheme.Chart.Background.ToArgb());
        }
        finally
        {
            AppTheme.SetLight(false);
        }
    }

    [Fact]
    public void TableThemeReusesSharedBrushes()
    {
        Assert.Same(AppTheme.Text, AppTheme.TableTheme.Text);
        Assert.Same(AppTheme.Muted, AppTheme.TableTheme.Muted);
        Assert.Same(AppTheme.Accent, AppTheme.TableTheme.Accent);
        Assert.Same(AppTheme.Up, AppTheme.TableTheme.Up);
        Assert.Same(AppTheme.Down, AppTheme.TableTheme.Down);
    }

    [Fact]
    public void ClientSourcesDoNotHardcodeColors()
    {
        var root = SourceRoot();
        var violations = new List<string>();
        var colorPattern = new Regex("#[0-9a-fA-F]{6,8}\\b", RegexOptions.Compiled);
        foreach (var project in new[] { "TqSdk.Desktop", "TqSdk.Chart.Avalonia", "TqSdk.Chart.Skia" })
        {
            foreach (var file in EnumerateSources(Path.Combine(root, project)))
            {
                if (file.EndsWith("AppTheme.cs", StringComparison.Ordinal)) continue;
                var text = File.ReadAllText(file);
                if (colorPattern.IsMatch(text))
                {
                    violations.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "颜色必须集中在 AppTheme.cs 管理： " + string.Join(", ", violations));
    }

    private static IEnumerable<string> EnumerateSources(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = file.Replace('\\', '/');
            if (relative.Contains("/bin/") || relative.Contains("/obj/")) continue;
            if (!file.EndsWith(".cs", StringComparison.Ordinal)
                && !file.EndsWith(".axaml", StringComparison.Ordinal)) continue;
            yield return file;
        }
    }

    private static string SourceRoot([CallerFilePath] string callerPath = "")
    {
        var testDirectory = Path.GetDirectoryName(callerPath)!;
        return Path.GetFullPath(Path.Combine(testDirectory, "..", "..", "src"));
    }
}
