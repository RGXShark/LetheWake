using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LetheWake.Core.Localization;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Offline contract checks for the unbundled Web console. Dynamic names and interactions
/// are exercised separately in the browser, without taking snapshots of the page layout.
/// </summary>
public sealed partial class WebConsoleAssetTests
{
    private static readonly XNamespace s_svg = "http://www.w3.org/2000/svg";
    private static readonly string s_root = FindWebRoot();

    [Fact]
    public void StylesScriptsAndModuleImports_ResolveWithExactFileNameCasing()
    {
        // The production host may serve these assets from a case-sensitive Linux filesystem.
        var files = Directory.EnumerateFiles(s_root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(s_root, path).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("index.html", files);
        var origin = new Uri("https://console.invalid/");
        foreach (var file in files)
        {
            var references = Path.GetExtension(file) switch
            {
                ".html" => HtmlAssets(),
                ".js" or ".mjs" => ModuleImports(),
                ".css" => StyleImports(),
                _ => null
            };
            if (references is null)
            {
                continue;
            }

            var content = File.ReadAllText(Path.Combine(s_root, file));
            var page = new Uri(origin, file);
            foreach (Match match in references.Matches(content))
            {
                var specifier = match.Groups[1].Value;
                var target = new Uri(page, specifier);
                if (target.Host != origin.Host)
                {
                    continue;
                }

                var path = Uri.UnescapeDataString(target.AbsolutePath.TrimStart('/'));
                Assert.True(files.Contains(path), $"{file} references missing resource '{specifier}' (resolved to '{path}').");
            }
        }
    }

    [Fact]
    public void SvgLibrary_HasUniqueIdsAndUsableViewBoxes()
    {
        var svg = XElement.Load(Path.Combine(s_root, "symbols.svg"));
        Assert.Equal(s_svg + "svg", svg.Name);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in svg.DescendantsAndSelf().Attributes("id"))
        {
            Assert.True(seen.Add(id.Value), $"Duplicate id '{id.Value}' in symbols.svg.");
        }

        var symbols = svg.Descendants(s_svg + "symbol").ToArray();
        Assert.NotEmpty(symbols);
        foreach (var symbol in symbols)
        {
            var id = (string?)symbol.Attribute("id");
            Assert.False(string.IsNullOrWhiteSpace(id), "Every SVG symbol needs an id.");
            var dimensions = ((string?)symbol.Attribute("viewBox") ?? string.Empty)
                .Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var values = dimensions.Select(value =>
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN).ToArray();
            Assert.True(values.Length == 4 && values.All(double.IsFinite) && values[2] > 0 && values[3] > 0,
                $"SVG symbol '{id}' needs a finite viewBox with positive width and height.");
            Assert.True(symbol.HasElements, $"Empty SVG symbol '{id}'.");
        }
    }

    [Fact]
    public void LiteralIconReferences_ResolveToSymbols()
    {
        var ids = XElement.Load(Path.Combine(s_root, "symbols.svg"))
            .Descendants(s_svg + "symbol").Attributes("id")
            .Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
        var references = FindLiterals(IconReferences()).ToArray();
        Assert.NotEmpty(references);
        foreach (var (file, name) in references)
        {
            Assert.True(ids.Contains(name), $"{file} references missing SVG symbol '{name}'.");
        }
    }

    [Theory]
    [InlineData(AppLanguage.ZhCn)]
    [InlineData(AppLanguage.EnUs)]
    public void LiteralWebMessages_ExistInCatalog(AppLanguage language)
    {
        var catalog = Messages.GetCatalog(language);
        var references = FindLiterals(WebMessages())
            .Concat(FindLiterals(ConsoleMessages()).Select(item => (item.File, Value: "web.ui." + item.Value)))
            .ToArray();
        Assert.NotEmpty(references);
        foreach (var (file, key) in references)
        {
            Assert.True(catalog.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value),
                $"{file} references missing or empty {language} message '{key}'.");
        }

        var symbols = XElement.Load(Path.Combine(s_root, "symbols.svg")).Descendants(s_svg + "symbol");
        foreach (var symbol in symbols)
        {
            var key = "web.catalog.symbol." + (string?)symbol.Attribute("id");
            Assert.True(catalog.ContainsKey(key), $"Missing {language} SVG catalog label '{key}'.");
        }
    }

    private static IEnumerable<(string File, string Value)> FindLiterals(Regex pattern)
    {
        foreach (var path in Directory.EnumerateFiles(s_root, "*", SearchOption.AllDirectories))
        {
            if (Path.GetExtension(path) is not (".html" or ".js" or ".mjs"))
            {
                continue;
            }

            foreach (Match match in pattern.Matches(File.ReadAllText(path)))
            {
                yield return (Path.GetRelativePath(s_root, path), match.Groups["value"].Value);
            }
        }
    }

    private static string FindWebRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return Path.Combine(dir.FullName, "src", "LetheWake.Host.Web", "wwwroot");
            }
        }
        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }

    [GeneratedRegex("""<(?:link|script)\b[^>]*?\b(?:href|src)\s*=\s*["']([^"']+\.(?:m?js|css)(?:[?#][^"']*)?)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAssets();

    [GeneratedRegex("""\b(?:import\s*(?:\(\s*)?|(?:import|export)\b[^;"']*?\bfrom\s*)["']([^"']+)["']""")]
    private static partial Regex ModuleImports();

    [GeneratedRegex("""@import\s+(?:url\(\s*)?["']?([^"'\s;)]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex StyleImports();

    // Match complete literals only. A prefix such as icon('day-' + symbol) is not an icon id.
    [GeneratedRegex("""\bicon\(\s*["'](?<value>[^"']+)["']\s*[,)]|symbols\.svg#(?<value>[^"'\s$<>]+)["']""")]
    private static partial Regex IconReferences();

    [GeneratedRegex("""\bt\(\s*["'](?<value>web\.[\w.-]+)["']\s*[,)]""")]
    private static partial Regex WebMessages();

    [GeneratedRegex("""\btr\(\s*["'](?<value>[\w.-]+)["']\s*[,)]""")]
    private static partial Regex ConsoleMessages();
}
