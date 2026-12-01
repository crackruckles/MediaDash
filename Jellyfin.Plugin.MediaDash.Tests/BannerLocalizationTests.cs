using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.MediaDash.I18n;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

// Banners, notices, the database popup and fix-run pause reasons are shown in the user's language.
// These tests keep every shipped locale complete for them, and keep the page, the scripts and the
// server pointing only at keys that exist.
public sealed class BannerLocalizationTests
{
    private static readonly Regex Placeholder = new(@"\{\d+\}", RegexOptions.Compiled);

    public static IEnumerable<object[]> Translations()
        => I18nCatalog.ListLocales().Where(l => l != "en").Select(l => new object[] { l });

    [Theory]
    [MemberData(nameof(Translations))]
    public void EveryLocaleTranslatesEveryBannerString(string locale)
    {
        using var en = Load("en");
        using var doc = Load(locale);
        foreach (var block in new[] { "banner", "pause" })
        {
            var expected = Flatten(en.RootElement.GetProperty(block));
            Assert.True(doc.RootElement.TryGetProperty(block, out var translated), $"'{locale}' has no '{block}' block.");
            var actual = Flatten(translated);
            Assert.Empty(expected.Keys.Except(actual.Keys));
            Assert.Empty(actual.Keys.Except(expected.Keys));
            foreach (var (key, english) in expected)
            {
                Assert.True(
                    Placeholders(english).SetEquals(Placeholders(actual[key])),
                    $"'{locale}' {block}.{key} uses different placeholders than English.");
                Assert.False(string.IsNullOrWhiteSpace(actual[key]), $"'{locale}' {block}.{key} is empty.");
            }
        }

        var html = doc.RootElement.GetProperty("html");
        foreach (var key in en.RootElement.GetProperty("html").EnumerateObject().Select(p => p.Name).Where(k => k.StartsWith("banner.", StringComparison.Ordinal)))
        {
            Assert.True(html.TryGetProperty(key, out var value) && !string.IsNullOrWhiteSpace(value.GetString()), $"'{locale}' is missing html.{key}.");
        }
    }

    [Fact]
    public void PageBannerKeysExistInEnglish()
    {
        using var en = Load("en");
        var html = en.RootElement.GetProperty("html");
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Jellyfin.Plugin.MediaDash", "Configuration", "configPage.html"));
        var keys = Regex.Matches(page, "data-i18n(?:-title)?=\"(banner\\.[^\"]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(html.TryGetProperty(key, out _), "configPage.html uses html." + key + ", which en.json does not define.");
        }
    }

    [Fact]
    public void ScriptBannerKeysExistInEnglish()
    {
        using var en = Load("en");
        var banner = en.RootElement.GetProperty("banner");
        var scripts = Directory.GetFiles(Path.Combine(RepoRoot(), "Jellyfin.Plugin.MediaDash", "Configuration", "scripts"), "*.js", SearchOption.AllDirectories);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var script in scripts)
        {
            var text = File.ReadAllText(script);
            foreach (Match m in Regex.Matches(text, @"\b(?:L|Lf|B|wizB)\('([A-Za-z]+)'"))
            {
                used.Add(m.Groups[1].Value);
            }

            foreach (Match m in Regex.Matches(text, @"\b(?:S|banner)\.(consolidate[A-Za-z]*|binWarn[A-Za-z]*)\b"))
            {
                used.Add(m.Groups[1].Value);
            }
        }

        Assert.Contains("tvdbBody", used);
        foreach (var key in used)
        {
            Assert.True(banner.TryGetProperty(key, out _), "A script uses STR.banner." + key + ", which en.json does not define.");
        }
    }

    [Fact]
    public void ServerPauseKeysExistInEnglish()
    {
        using var en = Load("en");
        var pause = en.RootElement.GetProperty("pause");
        var root = Path.Combine(RepoRoot(), "Jellyfin.Plugin.MediaDash");
        var sources = new[] { Path.Combine(root, "ScheduledTasks", "FixTask.cs"), Path.Combine(root, "Api", "MediaDashController.cs") };
        var keys = sources.SelectMany(path => Regex.Matches(File.ReadAllText(path), @"(?:LocalizedText\(|reasonText\.Add\(new\(|LocalizedText> \{ new\(|new\(anyDetected \? )""([A-Za-z]+)""(?: : ""([A-Za-z]+)"")?"))
            .SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value })
            .Where(k => k.Length > 0)
            .Distinct()
            .ToList();
        Assert.Contains("watching", keys);
        Assert.Contains("noWorkNoneWaiting", keys);
        foreach (var key in keys)
        {
            Assert.True(pause.TryGetProperty(key, out _), "The server sends pause key '" + key + "', which en.json does not define.");
        }
    }

    private static JsonDocument Load(string locale)
    {
        using var stream = I18nCatalog.OpenBestMatch(locale);
        return JsonDocument.Parse(stream);
    }

    private static Dictionary<string, string> Flatten(JsonElement element, string prefix = "")
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            var key = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in Flatten(property.Value, key + "."))
                {
                    result[pair.Key] = pair.Value;
                }
            }
            else
            {
                result[key] = property.Value.GetString() ?? string.Empty;
            }
        }

        return result;
    }

    private static HashSet<string> Placeholders(string text) => Placeholder.Matches(text).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Jellyfin.Plugin.MediaDash.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
