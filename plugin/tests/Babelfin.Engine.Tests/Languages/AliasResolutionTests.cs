using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Xunit;

namespace Babelfin.Engine.Tests.Languages;

/// <summary>Tags whose first subtag is an alias, alias targets read the way Resolve reads them, and which aliases shadow a code.</summary>
public class AliasResolutionTests
{
    private static readonly LanguageTable Table = LanguageTable.Default;

    private static LanguageTable WithAliases(params (string Raw, string Code)[] aliases)
    {
        var config = new PluginConfiguration();
        foreach (var (raw, code) in aliases)
        {
            config.LanguageAliases.Add(new LanguageAlias { Raw = raw, Code = code });
        }

        return new EngineServices(config).Languages;
    }

    [Theory]
    [InlineData("nb-NO", "nob-NO")]
    [InlineData("nb_NO", "nob-NO")]
    [InlineData("NB-no", "nob-NO")]
    [InlineData("nn-NO", "nno-NO")]
    [InlineData("iw-IL", "he-IL")]
    [InlineData("in-ID", "id-ID")]
    [InlineData("jp-JP", "ja-JP")]
    [InlineData("mo-MD", "ro-MD")]
    public void A_tag_whose_first_subtag_is_an_alias_keeps_its_other_subtags(string raw, string expected)
    {
        Assert.Equal(expected, Table.Resolve(raw)?.Code);
    }

    [Fact]
    public void Bokmal_with_a_region_is_still_Norwegian_Bokmal()
    {
        var tag = Table.Resolve("nb-NO");
        Assert.NotNull(tag);
        Assert.Equal("no", tag!.Base);
        Assert.Equal("nob", tag.Variety);
        Assert.Equal("NO", tag.Region);
        Assert.Equal(MatchQuality.Exact, Table.Match(Table.Resolve("nob")!, tag));
    }

    [Theory]
    [InlineData("nb", "nob")]
    [InlineData("nob-NO", "nob-NO")]
    [InlineData("no-NO", "no-NO")]
    [InlineData("he-IL", "he-IL")]
    [InlineData("id-ID", "id-ID")]
    [InlineData("iw", "he")]
    [InlineData("in", "id")]
    [InlineData("jp", "ja")]
    [InlineData("mo", "ro")]
    [InlineData("nor", "no")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-hk", "zh-Hant-HK")]
    [InlineData("es-MX", "es-419")]
    [InlineData("es-la", "es-419")]
    [InlineData("zh-min-nan", "nan")]
    [InlineData("chs", "zh-Hans")]
    [InlineData("cn", "zh")]
    [InlineData("sc", "zh-Hans")]
    [InlineData("tw", "zh-Hant")]
    [InlineData("srd", "srd")]
    [InlineData("Sardinian", "srd")]
    [InlineData("twi", "twi")]
    [InlineData("Japanese", "ja")]
    [InlineData("Norwegian (Bokmal)", "nob")]
    [InlineData("Spanish; Castilian", "es")]
    public void Codes_that_resolved_before_resolve_the_same(string raw, string expected)
    {
        Assert.Equal(expected, Table.Resolve(raw)?.Code);
    }

    [Theory]
    [InlineData("und-US")]
    [InlineData("xx-YY")]
    [InlineData("zz-ZZ")]
    [InlineData("qq-NO")]
    public void Unknown_first_subtags_still_resolve_to_nothing(string raw)
    {
        Assert.Null(Table.Resolve(raw));
    }

    [Fact]
    public void A_region_tagged_alias_in_an_external_file_name_is_recognised()
    {
        Assert.Equal("nob-NO", Table.ResolveWithHints(null, null, "/media/Movie (2001)/Movie (2001).nb-NO.srt")?.Code);
        Assert.Equal("he-IL", Table.ResolveWithHints(null, null, "Movie.iw-IL.forced.srt")?.Code);
    }

    [Fact]
    public void An_alias_to_another_alias_works()
    {
        var table = WithAliases(("nor", "nb"));

        Assert.NotNull(table.Resolve("nb")); // what the settings validator checks
        Assert.Equal("nob", table.Resolve("nor")?.Code);
        Assert.Equal("no", table.Resolve("no")?.Code);
        Assert.Equal("no", table.Resolve("Norwegian")?.Code);
        Assert.Equal("nob", new EngineServices(new PluginConfiguration { LanguageAliases = new() { new LanguageAlias { Raw = "nor", Code = "nb" } } })
            .Classifier.Classify(Selection.Fx.Audio(1, "nor")).Language?.Code);
    }

    [Theory]
    [InlineData("xx1", "jp", "ja")]
    [InlineData("xx2", "Japanese", "ja")]
    [InlineData("xx3", "chs", "zh-Hans")]
    [InlineData("xx4", "iw-IL", "he-IL")]
    [InlineData("xx5", "Spanish; Castilian", "es")]
    public void Alias_targets_are_read_the_way_Resolve_reads_them(string raw, string target, string expected)
    {
        var table = WithAliases((raw, target));

        Assert.NotNull(table.Resolve(target));
        Assert.Equal(expected, table.Resolve(raw)?.Code);
        Assert.Equal(Table.Resolve(target), table.Resolve(raw));
    }

    [Fact]
    public void Chains_of_admin_aliases_resolve_and_cycles_resolve_to_nothing()
    {
        var chain = WithAliases(("aaa1", "bbb1"), ("bbb1", "ccc1"), ("ccc1", "pob"));
        Assert.Equal("pt-BR", chain.Resolve("aaa1")?.Code);
        Assert.Equal("pt-BR", chain.Resolve("bbb1")?.Code);

        var cycle = WithAliases(("aaa1", "bbb1"), ("bbb1", "aaa1"), ("self1", "self1"));
        Assert.Null(cycle.Resolve("aaa1"));
        Assert.Null(cycle.Resolve("bbb1"));
        Assert.Null(cycle.Resolve("self1"));
        Assert.Equal("ja", cycle.Resolve("ja")?.Code);
    }

    [Fact]
    public void An_empty_alias_target_still_means_not_a_language()
    {
        var table = WithAliases(("zzz9", string.Empty));

        Assert.Null(table.Resolve("zzz9"));
    }

    [Fact]
    public void Zh_aliased_to_Mandarin_keeps_every_Chinese_spelling()
    {
        var table = WithAliases(("zh", "cmn"));

        Assert.Equal("cmn", table.Resolve("zh")?.Code);
        Assert.Equal("zh-Hans", table.Resolve("zh-Hans")?.Code);
        Assert.Equal("zh-Hant", table.Resolve("zh-Hant")?.Code);
        Assert.Equal("zh-Hans", table.Resolve("chs")?.Code);
        Assert.Equal("zh-Hant", table.Resolve("cht")?.Code);
        Assert.Equal("zh-Hans", table.Resolve("zh-CN")?.Code);
        Assert.Equal("zh-Hant", table.Resolve("zh-TW")?.Code);
        Assert.Equal("zh-Hant-HK", table.Resolve("zh-HK")?.Code);
        Assert.Equal("zh", table.Resolve("cn")?.Code);
        Assert.Equal("yue", table.Resolve("yue")?.Code);

        // The alias on the bare code covers its other spellings (Resolve's second look with the canonical spelling): they mean Mandarin too.
        var cmn = table.Resolve("cmn")!;
        foreach (var raw in new[] { "chi", "zho", "Chinese" })
        {
            var tag = table.Resolve(raw);
            Assert.NotNull(tag);
            Assert.Equal("cmn", tag!.Code);
            Assert.Equal("zh", tag.Base);
            Assert.Equal(MatchQuality.Exact, table.Match(tag, cmn));
            Assert.Equal(MatchQuality.Exact, table.Match(cmn, tag));
            Assert.Equal(MatchQuality.Exact, table.Match(tag, table.Resolve("zh")!));
        }

        // Every Chinese spelling still matches every other at least as well as on the built-in table (never None).
        var spellings = new[] { "zh", "chi", "zho", "Chinese", "cmn", "cn", "zh-Hans", "zh-Hant", "chs", "cht", "zh-CN", "zh-TW", "zh-HK" };
        foreach (var wanted in spellings)
        {
            foreach (var actual in spellings)
            {
                var before = Table.Match(Table.Resolve(wanted)!, Table.Resolve(actual)!);
                var after = table.Match(table.Resolve(wanted)!, table.Resolve(actual)!);
                if (before != MatchQuality.None)
                {
                    Assert.True(after != MatchQuality.None, wanted + " / " + actual);
                }
            }
        }

        Assert.Contains("zh", table.Codes);
        Assert.Contains("zh-Hans", table.Codes);
    }

    [Fact]
    public void No_aliased_to_Bokmal_keeps_Norwegian_together()
    {
        var table = WithAliases(("no", "nob"));

        // The alias on the bare code covers its other spellings (Resolve's second look with the canonical spelling).
        Assert.Equal("nob", table.Resolve("no")?.Code);
        Assert.Equal("nob", table.Resolve("nor")?.Code);
        Assert.Equal("nob", table.Resolve("Norwegian")?.Code);
        Assert.Equal("no", table.Resolve("nor")?.Base);
        Assert.Equal("nob", table.Resolve("nb")?.Code);
        Assert.Equal("nob", table.Resolve("nob")?.Code);
        Assert.Equal("nno", table.Resolve("nn")?.Code);
        Assert.Equal("nno", table.Resolve("nno")?.Code);
        Assert.Equal("no-NO", table.Resolve("no-NO")?.Code);
        Assert.Equal(MatchQuality.Exact, table.Match(table.Resolve("nob")!, table.Resolve("nor")!));

        // Every Norwegian spelling still matches every other at least as well as on the built-in table (never None). Nynorsk is left
        // out of the cross-check: the admin made "no" mean Bokmal, and Bokmal versus Nynorsk is None on the built-in table too.
        Assert.Equal(MatchQuality.Exact, table.Match(table.Resolve("nn")!, table.Resolve("nno")!));
        var spellings = new[] { "no", "nor", "Norwegian", "nb", "nob", "no-NO", "nb-NO" };
        foreach (var wanted in spellings)
        {
            foreach (var actual in spellings)
            {
                var before = Table.Match(Table.Resolve(wanted)!, Table.Resolve(actual)!);
                var after = table.Match(table.Resolve(wanted)!, table.Resolve(actual)!);
                if (before != MatchQuality.None)
                {
                    Assert.True(after != MatchQuality.None, wanted + " / " + actual);
                }
            }
        }
    }

    [Fact]
    public void Control_nor_to_nob_still_works()
    {
        Assert.Equal("nob", WithAliases(("nor", "nob")).Resolve("nor")?.Code);
    }

    [Fact]
    public void An_alias_to_a_different_language_still_shadows_the_two_letter_code()
    {
        var table = new LanguageTable(
            new[] { new LanguageEntry("ja", "jpn", null, "Japanese"), new LanguageEntry("en", "eng", null, "English") },
            new AliasTable(new Dictionary<string, string> { ["ja"] = "en" }),
            new VarietyKeywordTable(System.Array.Empty<VarietyKeyword>()));

        Assert.Equal("en", table.Resolve("ja")?.Code);
        Assert.Equal("jpn", table.Resolve("jpn")?.Code);
        Assert.Equal("jpn", table.Resolve("Japanese")?.Code);
        Assert.Contains("jpn", table.Codes);
    }

    [Fact]
    public void A_derived_name_names_its_own_row_even_when_its_code_is_aliased()
    {
        var table = WithAliases(("jpn", "ko"));

        Assert.Equal("ko", table.Resolve("jpn")?.Code);
        Assert.Equal("ja", table.Resolve("Japanese")?.Code);
        Assert.Equal("ja", table.Resolve("ja")?.Code);
    }

    [Fact]
    public void LanguageTag_code_is_stable_and_equality_ignores_the_cache()
    {
        var a = new LanguageTag("pt", null, null, "BR");
        var b = new LanguageTag("pt", null, null, "BR");
        Assert.Equal("pt-BR", a.Code);
        Assert.Same(a.Code, a.Code);
        Assert.Equal(a, b); // b has not built its code yet
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        var c = a with { Region = "PT" };
        Assert.Equal("pt-PT", c.Code);
        Assert.Equal("pt-BR", a.Code);
        Assert.NotEqual(a, c);
        Assert.Equal("yue-Hant", new LanguageTag("zh", "yue", "Hant", null).ToString());
    }
}
