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

    /// <summary>
    /// WPF-UI sets some of its accent brushes once and never again: they stay Windows' default blue, whatever accent
    /// color is chosen, and are hard to see in the dark theme.
    /// </summary>
    [Fact]
    public void Views_use_accent_brushes_that_follow_the_theme()
    {
        var app = Repository.PathOf("src", "SqlServerReplicator.App");
        var stale = Directory.EnumerateFiles(app, "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".xaml", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal))
            .Where(file => !Path.GetRelativePath(app, file).Split(Path.DirectorySeparatorChar)[0].Equals("obj", StringComparison.OrdinalIgnoreCase))
            .Where(file => StaleAccentPattern().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(app, file))
            .ToList();

        Assert.True(stale.Count == 0, "Use AccentTextFillColorPrimaryBrush or AccentFillColorDefaultBrush instead of SystemAccentColor*Brush in: " + string.Join(", ", stale));
    }

    [GeneratedRegex(@"SystemAccentColor(Primary|Secondary|Tertiary)Brush")]
    private static partial Regex StaleAccentPattern();

    /// <summary>
    /// Check boxes and buttons take an underscore in their text for a shortcut key and don't show it, so a table
    /// named Order_Lines would read OrderLines. Names go in a TextBlock inside them.
    /// </summary>
    [Fact]
    public void Names_are_not_the_text_of_check_boxes_and_buttons()
    {
        var app = Repository.PathOf("src", "SqlServerReplicator.App");
        var problems = Directory.EnumerateFiles(Path.Combine(app, "Views"), "*.xaml", SearchOption.AllDirectories)
            .SelectMany(file => NameAsContentPattern().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetFileName(file)}: {m.Value}"))
            .ToList();

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [GeneratedRegex(@"<(ui:Button|Button|CheckBox|RadioButton|Label)\b[^>]*\bContent=""\{Binding (\w+\.)*(Name|Title|Database|DisplayName|EffectiveName|QualifiedName)\b[^>]*")]
    private static partial Regex NameAsContentPattern();

    /// <summary>
    /// A wizard step checks itself again whenever one of its properties changes. Raising a change during that check goes
    /// round until the stack is full, and the app is gone without a word.
    /// </summary>
    [Fact]
    public void A_steps_check_raises_no_changes()
    {
        var checks = Directory.EnumerateFiles(Repository.PathOf("src", "SqlServerReplicator.App", "ViewModels"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => StepCheckPattern().Matches(File.ReadAllText(file)).Select(m => (File: Path.GetFileName(file), Code: m.Value)))
            .ToList();

        Assert.NotEmpty(checks);
        Assert.DoesNotContain(checks, c => c.Code.Contains("OnPropertyChanged", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"override string\? GetProblem\(\)\s*(=>.*?;\s*$|\{.*?^    \})", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex StepCheckPattern();

    /// <summary>
    /// In a plain list, screen readers hear an item's ToString(): without one of its own, that's the name of its class,
    /// or everything a record holds.
    /// </summary>
    [Fact]
    public void Items_of_plain_lists_say_what_they_are()
    {
        var source = Repository.PathOf("src");
        var types = Directory.EnumerateFiles(Path.Combine(source, "SqlServerReplicator.App", "Views"), "*.xaml", SearchOption.AllDirectories)
            .SelectMany(file => ItemTypePattern().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            .ToHashSet();
        Assert.Contains("SubscriberItem", types);

        var code = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(source, file).Split(Path.DirectorySeparatorChar).Contains("obj"))
            .Select(File.ReadAllText)
            .ToList();
        var silent = types.Where(type => !code.Any(text => SaysWhatItIs(text, type))).ToList();

        Assert.True(silent.Count == 0, "Override ToString() in: " + string.Join(", ", silent));

        static bool SaysWhatItIs(string text, string type) =>
            Regex.Match(text, $@"^public [\w ]*(class|record) {type}\b.*?^\}}", RegexOptions.Multiline | RegexOptions.Singleline) is { Success: true } declaration &&
            declaration.Value.Contains("override string ToString()", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"<ItemsControl\b[^>]*(?<!/)>(?:(?!</?ItemsControl[\s>]).)*?<DataTemplate DataType=""\{x:Type \w+:(\w+)\}""", RegexOptions.Singleline)]
    private static partial Regex ItemTypePattern();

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
