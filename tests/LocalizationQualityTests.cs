using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aiursoft.Manhours.Tests;

[TestClass]
public partial class LocalizationQualityTests
{
    private static readonly string ResourcesRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "src", "Aiursoft.Manhours", "Resources"));

    private static readonly string[] LlmLeakMarkers =
    [
        "</think>",
        "<think>",
        "...translation...",
        "Thus output something like",
        "```",
        "{{",
        "\\n"
    ];

    private static readonly char[] CantoneseColloquialChars =
    [
        '嘅', '喺', '唔', '係', '咁', '冇', '啲', '佢', '哋', '俾', '搵', '睇', '嚟', '嘢', '咗'
    ];

    private static readonly char[] SimplifiedOnlyForTraditional =
    [
        '体', '国', '发', '会', '为', '来', '时', '这', '后', '说', '对', '里', '关', '开', '点',
        '机', '学', '义', '书', '长', '门', '问', '间', '经', '动', '实', '当', '现', '从', '头',
        '无', '产', '见', '业', '电', '进', '设', '记', '该', '员', '给', '统', '认', '处', '变',
        '报', '号', '终', '称', '项', '询', '缓'
    ];

    [GeneratedRegex(@"\{\d+(?::[^}]+)?\}")]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]")]
    private static partial Regex CjkRegex();

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff]")]
    private static partial Regex KanaRegex();

    [GeneratedRegex(@"[\uac00-\ud7af\u1100-\u11ff]")]
    private static partial Regex HangulRegex();

    [GeneratedRegex(@"[\u0600-\u06ff]")]
    private static partial Regex ArabicRegex();

    [GeneratedRegex(@"[\u0e00-\u0e7f]")]
    private static partial Regex ThaiRegex();

    [GeneratedRegex(@"[\u0900-\u097f]")]
    private static partial Regex DevanagariRegex();

    [GeneratedRegex(@"[\u0370-\u03ff]")]
    private static partial Regex GreekRegex();

    [GeneratedRegex(@"[\u0400-\u04ff]")]
    private static partial Regex CyrillicRegex();

    [GeneratedRegex(@"(?:[A-Za-z][\u0370-\u04ff\u0900-\u097f\u0e00-\u0e7f]|[\u0370-\u04ff\u0900-\u097f\u0e00-\u0e7f][A-Za-z])")]
    private static partial Regex IntraWordMixedScriptRegex();

    private static IEnumerable<(string RelPath, string Culture, string Key, string Value)> EnumerateEntries()
    {
        Assert.IsTrue(Directory.Exists(ResourcesRoot), $"Resources directory not found: {ResourcesRoot}");
        foreach (var file in Directory.EnumerateFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(file);
            var parts = fileName.Split('.');
            if (parts.Length < 3)
            {
                continue;
            }

            var culture = parts[^2];
            var relPath = Path.GetRelativePath(ResourcesRoot, file);
            var doc = XDocument.Load(file);
            foreach (var data in doc.Root?.Elements("data") ?? [])
            {
                var key = data.Attribute("name")?.Value ?? string.Empty;
                var value = data.Element("value")?.Value ?? string.Empty;
                yield return (relPath, culture, key, value);
            }
        }
    }

    [TestMethod]
    public void Resx_HasNoLlmLeakOrReplacementChar()
    {
        var failures = new List<string>();
        foreach (var (relPath, _, key, value) in EnumerateEntries())
        {
            if (value.Contains('\uFFFD'))
            {
                failures.Add($"{relPath} [{key}]: contains U+FFFD replacement character");
            }

            foreach (var marker in LlmLeakMarkers)
            {
                if (value.Contains(marker, StringComparison.Ordinal) &&
                    !key.Contains(marker, StringComparison.Ordinal))
                {
                    failures.Add($"{relPath} [{key}]: contains leaked marker '{marker}'");
                }
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_HasConsistentPlaceholders()
    {
        var failures = new List<string>();
        foreach (var (relPath, _, key, value) in EnumerateEntries())
        {
            var keyPlaceholders = PlaceholderRegex().Matches(key).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var valPlaceholders = PlaceholderRegex().Matches(value).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (!keyPlaceholders.SequenceEqual(valPlaceholders))
            {
                failures.Add($"{relPath} [{key}]: placeholder mismatch (expected [{string.Join(",", keyPlaceholders)}], got [{string.Join(",", valPlaceholders)}])");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_HasNoCrossScriptLeaks()
    {
        var failures = new List<string>();
        foreach (var (relPath, culture, key, value) in EnumerateEntries())
        {
            if (culture is not ("zh-CN" or "zh-TW" or "zh-HK" or "ja-JP") && CjkRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: CJK leak in {culture}");
            if (culture != "ja-JP" && KanaRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Japanese kana leak in {culture}");
            if (culture != "ko-KR" && HangulRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Hangul leak in {culture}");
            if (culture != "ar-SA" && ArabicRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Arabic leak in {culture}");
            if (culture != "th-TH" && ThaiRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Thai leak in {culture}");
            if (culture != "hi-IN" && DevanagariRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Devanagari leak in {culture}");
            if (culture != "el-GR" && GreekRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Greek leak in {culture}");
            if (culture is not ("ru-RU" or "uk-UA") && CyrillicRegex().IsMatch(value))
                failures.Add($"{relPath} [{key}]: Cyrillic leak in {culture}");
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_HasNoIntraWordMixedScript()
    {
        var failures = new List<string>();
        foreach (var (relPath, _, key, value) in EnumerateEntries())
        {
            // Strip Devanagari danda (U+0964 / U+0965) immediately following ASCII words (standard Hindi punctuation).
            var normalized = value.Replace("\u0964", " ").Replace("\u0965", " ");
            if (IntraWordMixedScriptRegex().IsMatch(normalized))
            {
                failures.Add($"{relPath} [{key}]: intra-word mixed script => {value}");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_TraditionalChineseUsesFormalStandardCharacters()
    {
        var failures = new List<string>();
        foreach (var (relPath, culture, key, value) in EnumerateEntries())
        {
            if (culture == "zh-HK" && value.IndexOfAny(CantoneseColloquialChars) >= 0)
            {
                failures.Add($"{relPath} [{key}]: colloquial Cantonese in zh-HK => {value}");
            }

            if (culture is "zh-TW" or "zh-HK" && value.IndexOfAny(SimplifiedOnlyForTraditional) >= 0)
            {
                failures.Add($"{relPath} [{key}]: simplified character in {culture} => {value}");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_HasNoUnpairedBackticks()
    {
        var failures = new List<string>();
        foreach (var (relPath, _, key, value) in EnumerateEntries())
        {
            if (key.Count(c => c == '`') % 2 == 0 && value.Count(c => c == '`') % 2 == 1)
            {
                failures.Add($"{relPath} [{key}]: unpaired backtick => {value}");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }

    [TestMethod]
    public void Resx_HasNoCaseInsensitiveDuplicateKeys()
    {
        var failures = new List<string>();
        foreach (var file in Directory.EnumerateFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(ResourcesRoot, file);
            var doc = XDocument.Load(file);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var data in doc.Root?.Elements("data") ?? [])
            {
                var key = data.Attribute("name")?.Value ?? string.Empty;
                if (!seen.Add(key))
                {
                    failures.Add($"{relPath}: case-insensitive duplicate key '{key}'");
                }
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Take(20)));
    }
}
