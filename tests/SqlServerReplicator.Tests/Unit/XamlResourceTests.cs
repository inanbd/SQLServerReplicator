using System.Text.RegularExpressions;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>
/// Checks what WPF only finds out on Windows, when a template is built: a StaticResource in one of the dictionaries
/// App.xaml merges sees that file, the dictionaries merged before it and WPF-UI's, but not the resources App.xaml
/// defines itself or dictionaries merged after it. Building such a template throws during layout, which ends the app
/// (it did, for every wizard's Review step, until the first run on Windows).
/// </summary>
public partial class XamlResourceTests
{
    [Fact]
    public void Merged_dictionaries_only_use_static_resources_they_can_see()
    {
        var appXaml = File.ReadAllText(Repository.PathOf("src", "SqlServerReplicator.App", "App.xaml"));
        var merged = SourcePattern().Matches(appXaml).Select(m => m.Groups[1].Value.TrimStart('/')).ToList();
        Assert.NotEmpty(merged);

        var definitions = merged.ToDictionary(file => file, file => Keys(Read(file)));
        var appOwn = Keys(appXaml).Except(definitions.Values.SelectMany(k => k)).ToHashSet();
        var problems = new List<string>();
        for (var i = 0; i < merged.Count; i++)
        {
            var visible = merged.Take(i + 1).SelectMany(file => definitions[file]).ToHashSet();
            var later = merged.Skip(i + 1).SelectMany(file => definitions[file]).ToHashSet();
            foreach (var key in StaticPattern().Matches(Read(merged[i])).Select(m => m.Groups[1].Value).Distinct())
            {
                if (!visible.Contains(key) && (appOwn.Contains(key) || later.Contains(key)))
                {
                    problems.Add($"{merged[i]} uses {{StaticResource {key}}}, which it can't see: use DynamicResource, or define it earlier.");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static string Read(string relative) =>
        File.ReadAllText(Repository.PathOf(["src", "SqlServerReplicator.App", .. relative.Split('/')]));

    private static HashSet<string> Keys(string xaml) => KeyPattern().Matches(xaml).Select(m => m.Groups[1].Value).ToHashSet();

    [GeneratedRegex(@"<ResourceDictionary\s+Source=""([^""]+)""")]
    private static partial Regex SourcePattern();

    [GeneratedRegex(@"x:Key=""([^""{}]+)""")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\{StaticResource\s+([A-Za-z_][\w.]*)\s*\}")]
    private static partial Regex StaticPattern();
}
