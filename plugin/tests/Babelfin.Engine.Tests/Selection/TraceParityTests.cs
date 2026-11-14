using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Babelfin.Engine.Tests.Regression;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Pins the full trace (code, track index, text and arguments) and the explanation of every decision in
/// <see cref="SelectionSafetyTests.TraceCorpus"/> and <see cref="TraceVariantTests.Corpus"/>, with the trace captured eagerly and deferred.
/// A refactor of how the trace is built must leave every entry byte-identical.
/// </summary>
/// <remarks>
/// Entry format: the fixture name, then one line per trace line as <c>code|index|text|key=value;key=value</c> (index "-" when none,
/// arguments sorted ordinally by key), then <c>=&gt; explanation</c>. The variant snapshot keeps every entry in full text; the much larger
/// corpus snapshot keeps one digest per entry (<see cref="Digest"/>) in TraceParityTests.Corpus.cs, because it is generated. On a mismatch
/// the test writes every actual entry to a file in the temp folder and names it in the failure, so a deliberate wording change can be pasted
/// in: for the variants as C# raw string literals, for the corpus in full text followed by the complete digest array as a C# initializer.
/// </remarks>
public partial class TraceParityTests
{
    private const string DigestMarker = "// ---- CorpusDigests initializer for TraceParityTests.Corpus.cs ----";

    [Fact]
    public void VariantCorpus_MatchesSnapshot_EagerAndDeferred()
    {
        var corpus = TraceVariantTests.Corpus();
        var eager = corpus.Select(v => Snapshot(v.Name, TraceVariantTests.Decide(v, includeTrace: true))).ToList();
        var deferred = corpus.Select(v => Snapshot(v.Name, TraceVariantTests.Decide(v, includeTrace: false))).ToList();
        Check(VariantSnapshot, eager, deferred, "variants");
    }

    [Fact]
    public void TraceCorpus_MatchesSnapshot_EagerAndDeferred()
    {
        var eager = SelectionSafetyTests.TraceCorpus().Select((d, i) => Snapshot(CorpusName(i), d)).ToList();
        var deferred = SelectionSafetyTests.TraceCorpus(includeTrace: false).Select((d, i) => Snapshot(CorpusName(i), d)).ToList();
        CheckDigests(CorpusDigests, eager, deferred, "corpus");
    }

    private static string CorpusName(int position) => "corpus/" + position.ToString("D4", CultureInfo.InvariantCulture);

    /// <summary>An entry's digest: the first 16 lower-case hexadecimal characters of the SHA-256 of its UTF-8 bytes.</summary>
    /// <param name="entry">The entry, exactly as <see cref="Snapshot"/> returns it.</param>
    /// <returns>The digest.</returns>
    internal static string Digest(string entry) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry)))[..16];

    /// <summary>One decision as snapshot text.</summary>
    /// <param name="name">The fixture name.</param>
    /// <param name="decision">The decision.</param>
    /// <returns>The entry.</returns>
    internal static string Snapshot(string name, Decision decision)
    {
        var lines = new List<string> { name };
        lines.AddRange(decision.Trace.Select(Line));
        lines.Add("=> " + decision.Explain());
        return string.Join("\n", lines);
    }

    private static string Line(TraceLine line) =>
        line.Code + "|" + (line.TrackIndex?.ToString(CultureInfo.InvariantCulture) ?? "-") + "|" + line.Text + "|"
        + string.Join(";", (line.Args ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));

    private static string NameOf(string entry) => entry.Split('\n')[0];

    private static void Check(IReadOnlyList<string> expected, IReadOnlyList<string> eager, IReadOnlyList<string> deferred, string label)
    {
        // Eager and deferred capture must describe the same decision line for line.
        Assert.Equal(eager.Count, deferred.Count);
        for (var i = 0; i < eager.Count; i++)
        {
            Assert.Equal(eager[i], deferred[i]);
        }

        var wanted = expected.Select(entry => entry.Replace("\r\n", "\n", StringComparison.Ordinal)).ToList();
        if (wanted.SequenceEqual(eager, StringComparer.Ordinal))
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), "babelfin-trace-parity-" + label + ".txt");
        File.WriteAllText(path, Render(eager), new UTF8Encoding(false));
        var byName = wanted.GroupBy(NameOf, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture, $"{label}: {eager.Count} actual entries, {wanted.Count} expected. Actual snapshot written to {path}.");
        foreach (var name in byName.Keys.Except(eager.Select(NameOf), StringComparer.Ordinal).Take(5))
        {
            report.Append("\nExpected entry with no actual decision: ").Append(name);
        }

        foreach (var actual in eager.Where(a => !byName.TryGetValue(NameOf(a), out var known) || !string.Equals(known, a, StringComparison.Ordinal)).Take(5))
        {
            report.Append("\n--- expected\n").Append(byName.TryGetValue(NameOf(actual), out var expectedEntry) ? expectedEntry : "(none)").Append("\n--- actual\n").Append(actual);
        }

        Assert.Fail(report.ToString());
    }

    // The corpus check: eager and deferred compared in full text, the snapshot by digest (entry i is fixture CorpusName(i)).
    private static void CheckDigests(IReadOnlyList<string> expected, IReadOnlyList<string> eager, IReadOnlyList<string> deferred, string label)
    {
        // Eager and deferred capture must describe the same decision line for line.
        Assert.Equal(eager.Count, deferred.Count);
        for (var i = 0; i < eager.Count; i++)
        {
            Assert.Equal(eager[i], deferred[i]);
        }

        var actual = eager.Select(Digest).ToList();
        var differing = Enumerable.Range(0, Math.Max(expected.Count, actual.Count))
            .Where(i => i >= expected.Count || i >= actual.Count || !string.Equals(expected[i], actual[i], StringComparison.Ordinal))
            .ToList();
        if (differing.Count == 0)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), "babelfin-trace-parity-" + label + ".txt");
        var file = new StringBuilder();
        file.Append("// ---- Every actual entry, in full text ----\n");
        foreach (var entry in eager)
        {
            file.Append(entry).Append("\n\n");
        }

        file.Append(DigestMarker).Append('\n').Append(RenderDigests(actual));
        File.WriteAllText(path, file.ToString(), new UTF8Encoding(false));
        var names = differing.Take(10).Select(i => i < eager.Count ? NameOf(eager[i]) : CorpusName(i));
        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture, $"{label}: {differing.Count} entries differ ({actual.Count} actual, {expected.Count} expected); ");
        report.Append("first differing: ").Append(string.Join(", ", names)).Append(". ");
        report.Append(CultureInfo.InvariantCulture, $"Every actual entry in full text and, after the line \"{DigestMarker}\", the complete digest array ");
        report.Append("for TraceParityTests.Corpus.cs are written to ").Append(path).Append('.');
        Assert.Fail(report.ToString());
    }

    // The digest array as the C# initializer in TraceParityTests.Corpus.cs: six digests per line.
    private static string RenderDigests(IReadOnlyList<string> digests)
    {
        var sb = new StringBuilder();
        sb.Append("    private static readonly string[] CorpusDigests =\n    {\n");
        for (var i = 0; i < digests.Count; i += 6)
        {
            sb.Append("        ").Append(string.Join(" ", digests.Skip(i).Take(6).Select(d => "\"" + d + "\","))).Append('\n');
        }

        sb.Append("    };\n");
        return sb.ToString();
    }

    private static string Render(IEnumerable<string> entries)
    {
        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            sb.Append("        \"\"\"\n");
            foreach (var line in entry.Split('\n'))
            {
                sb.Append("        ").Append(line).Append('\n');
            }

            sb.Append("        \"\"\",\n");
        }

        return sb.ToString();
    }

    /// <summary>The snapshot of <see cref="TraceVariantTests.Corpus"/>, in its order.</summary>
    private static readonly string[] VariantSnapshot =
    {
        """
        v/unknown-in-my-languages
        profile.language.unknown|-|"Elvish9" in My languages isn't a language Babelfin recognises, so it was ignored.|field=My languages;value=Elvish9
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/unknown-in-languages-for-subtitles
        profile.language.unknown|-|"Elvish9" in Languages for subtitles isn't a language Babelfin recognises, so it was ignored.|field=Languages for subtitles;value=Elvish9
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/unknown-in-subtitle-languages
        profile.language.unknown|-|"Elvish9" in your subtitle languages isn't a language Babelfin recognises, so it was ignored.|field=your subtitle languages;value=Elvish9
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/unknown-in-burned-in
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: full (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=full
        profile.language.unknown|-|"Elvish9" in the burned-in languages isn't a language Babelfin recognises, so it was ignored.|field=the burned-in languages;value=Elvish9
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): your setting for audio in My languages.
        """,
        """
        v/unknown-library-usual
        profile.language.unknown|-|"Elvish9" (this library's usual original language) isn't a language Babelfin recognises, so it was ignored.|field=this library's usual original language;value=Elvish9
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/unknown-title-original
        profile.language.unknown|-|"Elvish9" (the title's original language) isn't a language Babelfin recognises, so it was ignored.|field=the title's original language;value=Elvish9
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/unknown-unlabelled-audio-language
        profile.language.unknown|-|"Elvish9" (the server's language for audio tracks with no language) isn't a language Babelfin recognises, so it was ignored.|field=the server's language for audio tracks with no language;value=Elvish9
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (no language is set for audio tracks with no language).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-in-audio-steps
        profile.language.unknown|-|"Elvish9" in your audio steps isn't a language Babelfin recognises, so it was ignored.|field=your audio steps;value=Elvish9
        audio.step.skipped|-|Step 1 ("Elvish9") was skipped: "Elvish9" isn't a recognised language.|kind=Language;reason="Elvish9" isn't a recognised language;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/original-from-metadata
        audio.original.known|-|The original language is Japanese (from metadata).|from=metadata;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/original-from-flag
        audio.original.known|2|The original language is Japanese (from the track flagged original, #2).|from=the track flagged original, #2;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/assumed-original-rule
        audio.original.known|-|The original language is Japanese (from metadata).|from=metadata;language=ja;name=Japanese
        audio.unlabelled.assumed|1|Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language: the original language).|index=1;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese (assumed)).|index=1;kind=FirstTrack;name=Japanese (assumed);source=your everyday settings;step=1
        audio.notunderstood|1|Japanese (assumed) is outside My languages.|name=Japanese (assumed)
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese (assumed);reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (assumed) (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/assumed-library-rule
        audio.unlabelled.assumed|1|Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language: this library's usual original language).|index=1;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese (assumed)).|index=1;kind=FirstTrack;name=Japanese (assumed);source=your everyday settings;step=1
        audio.notunderstood|1|Japanese (assumed) is outside My languages.|name=Japanese (assumed)
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese (assumed);reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (assumed) (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/assumed-specific-rule
        audio.unlabelled.assumed|1|Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language).|index=1;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese (assumed)).|index=1;kind=FirstTrack;name=Japanese (assumed);source=your everyday settings;step=1
        audio.notunderstood|1|Japanese (assumed) is outside My languages.|name=Japanese (assumed)
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese (assumed);reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (assumed) (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/assumed-only-track-rule
        audio.original.known|-|The original language is Japanese (from metadata).|from=metadata;language=ja;name=Japanese
        audio.unlabelled.assumed|1|Audio #1 has no language; assumed Japanese (it's the only audio track, so it's taken as the original language).|index=1;language=ja;name=Japanese
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese (assumed)).|index=1;kind=FirstTrack;name=Japanese (assumed);source=your everyday settings;step=1
        audio.notunderstood|1|Japanese (assumed) is outside My languages.|name=Japanese (assumed)
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese (assumed);reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (assumed) (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-original-rule-no-original
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the original language is unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-library-rule-no-usual
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (this library has no usual original language).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-specific-rule-no-language
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (no language is set for audio tracks with no language).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-not-only-track
        audio.original.known|-|The original language is Japanese (from metadata).|from=metadata;language=ja;name=Japanese
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (it isn't the only audio track).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-only-track-no-original
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the original language is unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-rule-unknown
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the server's setting leaves audio tracks with no language unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/no-audio-outside
        audio.none|-|This file has no audio tracks.|
        audio.unknown|-|With no audio, it counts as outside My languages (your setting for unknown audio).|
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=;reason=notUnderstood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: none in this file. Subtitles: off (your settings).
        """,
        """
        v/no-audio-counts-in
        audio.none|-|This file has no audio tracks.|
        audio.unknown|-|With no audio, it counts as in My languages (your setting for unknown audio).|
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=;reason=understood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: none in this file. Subtitles: off (your settings).
        """,
        """
        v/unknown-audio-counts-in-subs-off
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the server's setting leaves audio tracks with no language unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as in My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=unknown language;reason=understood;understood=unknown;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/unknown-audio-counts-in-partial
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the server's setting leaves audio tracks with no language unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as in My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: partial (your setting when the audio is in My languages).|audio=unknown language;reason=understood;understood=unknown;want=partial
        subs.matched|2|Subtitle #2 (English partial) is the best match in English.|coverage=identified;firstName=English;index=2;kind=partial;language=en;name=English;position=1
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, from your settings.
        """,
        """
        v/partial-understood
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: partial (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=partial
        subs.matched|2|Subtitle #2 (English partial) is the best match in English.|coverage=identified;firstName=English;index=2;kind=partial;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, because English is in My languages.
        """,
        """
        v/partial-outside
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: partial (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=partial
        subs.matched|2|Subtitle #2 (English partial) is the best match in English.|coverage=identified;firstName=English;index=2;kind=partial;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, from your settings.
        """,
        """
        v/audio-manual
        audio.manual|2|Audio #2 (Japanese) matches your earlier track change (score 6).|index=2;name=Japanese;score=6
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#2): remembered from your track change. Subtitles: off (your settings).
        """,
        """
        v/audio-manual-nomatch
        audio.manual.nomatch|-|Your earlier audio change matches no track in this file, so your audio steps decide.|
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/audio-video-default
        audio.videodefault|2|The audio is left to the video: audio #2 (Japanese).|filtered=false;index=2;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#2): the video's default. Subtitles: off (your settings).
        """,
        """
        v/audio-video-default-filtered
        audio.videodefault|2|The video default was skipped by your audio preferences; audio #2 (English) in the same language plays instead.|filtered=true;index=2;name=English;source=your everyday settings;step=1
        audio.understood|2|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#2): another track in the same language replaces the skipped video default. Subtitles: off (English is in My languages).
        """,
        """
        v/audio-video-default-metadata-missing
        audio.step.skipped|-|Step 1 (the original language) was skipped: the title's metadata has no original language.|kind=OriginalLanguage;reason=the title's metadata has no original language;step=1
        audio.videodefault|1|The audio is left to the video: audio #1 (Japanese).|filtered=false;index=1;name=Japanese (original language missing from metadata);source=your everyday settings;step=2
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (original language missing from metadata) (#1): the video's default. Subtitles: off (your settings).
        """,
        """
        v/step-original
        audio.original.known|-|The original language is Japanese (from metadata).|from=metadata;language=ja;name=Japanese
        audio.step.matched|2|Step 1 (the original language, Japanese) of your everyday settings matched audio #2 (Japanese).|index=2;kind=OriginalLanguage;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/step-library-usual
        audio.step.matched|2|Step 1 (this library's usual original language, Japanese) of your everyday settings matched audio #2 (Japanese).|index=2;kind=LibraryUsualOriginalLanguage;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/step-language-titled
        audio.step.matched|2|Step 1 (Japanese titled "Stereo") of your everyday settings matched audio #2 (Japanese).|index=2;kind=Language;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (your settings).
        """,
        """
        v/step-my-languages-with-sources
        audio.step.matched|1|Step 1 (your languages, English) of your Anime library rule matched audio #1 (English).|index=1;kind=MyLanguages;name=English;source=your Anime library rule;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages, from the admin's everyday default).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your Anime library rule, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/step-file-default
        audio.step.matched|2|Step 1 (the file's default track) of your everyday settings matched audio #2 (English).|index=2;kind=FileDefault;name=English;source=your everyday settings;step=1
        audio.understood|2|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#2): your everyday settings, step 1. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-no-language-set
        audio.step.skipped|-|Step 1 (a language) was skipped: no language is set for this step.|kind=Language;reason=no language is set for this step;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-original-unknown
        audio.step.skipped|-|Step 1 (the original language) was skipped: the original language is unknown.|kind=OriginalLanguage;reason=the original language is unknown;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-no-library-usual
        audio.step.skipped|-|Step 1 (this library's usual original language) was skipped: this library has no usual original language.|kind=LibraryUsualOriginalLanguage;reason=this library has no usual original language;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-my-languages-empty
        audio.step.skipped|-|Step 1 (your languages) was skipped: My languages is empty.|kind=MyLanguages;reason=My languages is empty;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.notunderstood|1|English is outside My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=English;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (your settings).
        """,
        """
        v/skip-my-languages-several
        audio.step.skipped|-|Step 1 (your languages) was skipped: no English audio track; no German audio track; no French audio track.|kind=MyLanguages;reason=no English audio track; no German audio track; no French audio track;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=2
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: off (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=off
        subs.off|-|Subtitles are off in your settings.|
        => Audio: Japanese (#1): your everyday settings, step 2. Subtitles: off (your settings).
        """,
        """
        v/skip-titled
        audio.step.skipped|-|Step 1 (English titled "Director") was skipped: no English audio track with "Director" in its title.|kind=Language;reason=no English audio track with "Director" in its title;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-only-commentary-in-language
        audio.step.skipped|-|Step 1 (Japanese) was skipped: the only Japanese audio is commentary or audio description.|kind=Language;reason=the only Japanese audio is commentary or audio description;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-no-default-flag
        audio.step.skipped|-|Step 1 (the file's default track) was skipped: no audio track is flagged default.|kind=FileDefault;reason=no audio track is flagged default;step=1
        audio.step.matched|1|Step 2 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/skip-default-avoided
        audio.step.skipped|-|Step 1 (the file's default track) was skipped: the default track is commentary or audio description.|kind=FileDefault;reason=the default track is commentary or audio description;step=1
        audio.step.matched|2|Step 2 (the first track) of your everyday settings matched audio #2 (English).|index=2;kind=FirstTrack;name=English;source=your everyday settings;step=2
        audio.understood|2|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#2): your everyday settings, step 2. Subtitles: off (English is in My languages).
        """,
        """
        v/fallback-only-avoided
        audio.step.skipped|-|Step 1 (the first track) was skipped: only commentary or audio-description tracks exist.|kind=FirstTrack;reason=only commentary or audio-description tracks exist;step=1
        audio.fallback|1|Only commentary or audio-description tracks exist, so audio #1 (English) was used.|index=1;name=English
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): no audio step matched, so the best remaining track. Subtitles: off (English is in My languages).
        """,
        """
        v/fallback-tie-breaks
        audio.step.skipped|-|Step 1 (Japanese) was skipped: no Japanese audio track.|kind=Language;reason=no Japanese audio track;step=1
        audio.fallback|1|No audio step matched, so audio #1 (English) was chosen by the tie-breaks.|index=1;name=English
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): no audio step matched, so the best remaining track. Subtitles: off (English is in My languages).
        """,
        """
        v/matched-outside
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): Japanese is outside My languages.
        """,
        """
        v/skipped-partial
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.partial|2|Subtitle #2 (Signs & Songs) was skipped: it's partial.|index=2;label=Signs & Songs
        subs.matched|3|Subtitle #3 (English full) is the best match in English.|coverage=identified;firstName=English;index=3;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the Signs & Songs track (#2) was skipped because it's partial.
        """,
        """
        v/skipped-partial-long-title
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.partial|2|Subtitle #2 (Signs and Songs, extended edition versi…) was skipped: it's partial.|index=2;label=Signs and Songs, extended edition versi…
        subs.matched|3|Subtitle #3 (English full) is the best match in English.|coverage=identified;firstName=English;index=3;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the Signs and Songs, extended edition versi… track (#2) was skipped because it's partial.
        """,
        """
        v/skipped-image-forced
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: partial (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=partial
        subs.skipped.image|2|Subtitle #2 (forced) was skipped: it's an image track and you chose text only.|index=2;label=forced
        subs.matched|3|Subtitle #3 (English partial) is the best match in English.|coverage=identified;firstName=English;index=3;kind=partial;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#3): signs and songs only, because English is in My languages.
        """,
        """
        v/skipped-full-and-sdh
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: partial (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=partial
        subs.skipped.full|2|Subtitle #2 (full) was skipped: only partial subtitles are wanted.|index=2;label=full
        subs.skipped.full|3|Subtitle #3 (SDH) was skipped: only partial subtitles are wanted.|index=3;label=SDH
        subs.matched|4|Subtitle #4 (English partial) is the best match in English.|coverage=identified;firstName=English;index=4;kind=partial;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#4): signs and songs only, because English is in My languages.
        """,
        """
        v/skipped-partial-no-title
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.partial|2|Subtitle #2 (partial) was skipped: it's partial.|index=2;label=partial
        subs.matched|3|Subtitle #3 (English full) is the best match in English.|coverage=identified;firstName=English;index=3;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the partial track (#2) was skipped because it's partial.
        """,
        """
        v/skipped-sdh
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.sdh|2|Subtitle #2 (SDH) was skipped: it's SDH, which you avoid, and a full track exists.|index=2;label=SDH
        subs.matched|3|Subtitle #3 (English full) is the best match in English.|coverage=identified;firstName=English;index=3;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): Japanese is outside My languages.
        """,
        """
        v/matched-next-language
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.language|-|No usable German subtitles.|language=de;name=German
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=German;index=2;kind=full;language=en;name=English;position=2
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): nothing usable in German, so your next language.
        """,
        """
        v/matched-forced-unknown-coverage
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.matched|2|Subtitle #2 (English forced) is the best match in English.|coverage=unknown;firstName=English;index=2;kind=forced;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English forced (#2): a forced track in the requested language; its metadata does not identify dialogue coverage.
        """,
        """
        v/always-show-subtitles
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: full (Always show subtitles is on).|audio=English;reason=always;understood=true;want=full
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): Always show subtitles is on.
        """,
        """
        v/understood-full-setting
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: full (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=full
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): your setting for audio in My languages.
        """,
        """
        v/matched-unknown-audio
        audio.unlabelled.unknown|1|Audio #1 has no language and stays unknown (the server's setting leaves audio tracks with no language unknown).|index=1
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (unknown language).|index=1;kind=FirstTrack;name=unknown language;source=your everyday settings;step=1
        audio.unknown|1|The language of audio #1 is unknown, so it counts as outside My languages (your setting).|index=1
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=unknown language;reason=notUnderstood;understood=unknown;want=full
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: unknown language (#1): your everyday settings, step 1. Subtitles: English full (#2): the audio language is unknown.
        """,
        """
        v/burned-in
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.burnedin|-|English subtitles are burned into the picture, so no subtitle track is picked.|language=en;name=English
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none (English is burned in).
        """,
        """
        v/manual-off
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.manual.off|-|You turned subtitles off by hand earlier, so they stay off.|
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: off (you turned them off).
        """,
        """
        v/manual-subtitle-unlabelled
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.manual|2|Subtitle #2 (full, no language tag) matches your earlier track change (score 6).|index=2;kind=full;name=an unknown language;score=6
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#2): remembered from your track change.
        """,
        """
        v/manual-subtitle-nomatch
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.manual.nomatch|-|Your earlier subtitle change matches no track in this file, so your subtitle settings decide.|
        subs.matched|2|Subtitle #2 (English full) is the best match in English.|coverage=identified;firstName=English;index=2;kind=full;language=en;name=English;position=1
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): Japanese is outside My languages.
        """,
        """
        v/recomputed-shown
        audio.step.matched|2|Step 1 (Japanese) of your everyday settings matched audio #2 (Japanese).|index=2;kind=Language;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: the video's default (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=the video's default
        subs.videodefault|4|Jellyfin's subtitle policy was recalculated for the chosen audio.|index=4;kind=full;name=English;recomputed=true
        => Audio: Japanese (#2): your everyday settings, step 1. Subtitles: English full (#4): Jellyfin's policy for the chosen audio.
        """,
        """
        v/recomputed-none
        audio.step.matched|2|Step 1 (Japanese) of your everyday settings matched audio #2 (Japanese).|index=2;kind=Language;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|2|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: the video's default (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=the video's default
        subs.videodefault|-|Jellyfin's subtitle policy was recalculated for the chosen audio.|index=;kind=;name=;recomputed=true
        => Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (Jellyfin's policy for the chosen audio).
        """,
        """
        v/left-to-video
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: the video's default (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=the video's default
        subs.videodefault|-|The subtitles are left to the video.|
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default.
        """,
        """
        v/left-to-video-shown
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: the video's default (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=the video's default
        subs.videodefault|2|The subtitles are left to the video: subtitle #2 (full, no language tag).|index=2;kind=full;name=an unknown language
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#2): the video's default.
        """,
        """
        v/unlabelled-left-one
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.unlabelled.ignored|2|Subtitle #2 has no language, so it was ignored.|index=2
        subs.skipped.language|-|No usable English subtitles.|language=en;name=English
        subs.nothing|-|No full subtitles in English.|tried=English
        subs.unlabelled.videodefault|-|No labelled subtitle track matched, but 1 subtitle track has no language, so Jellyfin decides the subtitles.|count=1;tried=English
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default (nothing labelled in English; some tracks have no language).
        """,
        """
        v/unlabelled-left-two-shown
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.unlabelled.ignored|2|Subtitle #2 has no language, so it was ignored.|index=2
        subs.unlabelled.ignored|3|Subtitle #3 has no language, so it was ignored.|index=3
        subs.skipped.language|-|No usable English subtitles.|language=en;name=English
        subs.nothing|-|No full subtitles in English.|tried=English
        subs.unlabelled.videodefault|3|No labelled subtitle track matched, but 2 subtitle tracks have no language, so Jellyfin decides the subtitles: subtitle #3 (full, no language tag).|count=2;index=3;kind=full;name=an unknown language;tried=English
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#3): the video's default (nothing labelled in English; some tracks have no language).
        """,
        """
        v/unlabelled-left-no-languages
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.unlabelled.ignored|2|Subtitle #2 has no language, so it was ignored.|index=2
        subs.nothing|-|No subtitle languages are set.|tried=
        subs.unlabelled.videodefault|-|No labelled subtitle track matched, but 1 subtitle track has no language, so Jellyfin decides the subtitles.|count=1;tried=
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default (no labelled track matched; some tracks have no language).
        """,
        """
        v/nothing-no-languages
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.nothing|-|No subtitle languages are set.|tried=
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none (no subtitle languages set).
        """,
        """
        v/nothing-and-others
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.language|-|No usable German subtitles.|language=de;name=German
        subs.skipped.language|-|No usable French subtitles.|language=fr;name=French
        subs.skipped.language|-|No usable Italian subtitles.|language=it;name=Italian
        subs.skipped.language|-|No usable Spanish subtitles.|language=es;name=Spanish
        subs.nothing|-|No full subtitles in German, French, Italian and others.|tried=German, French, Italian and others
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none found in German, French, Italian and others.
        """,
        """
        v/fallback-partial-in-reads
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.language|-|No usable German subtitles.|language=de;name=German
        subs.nothing|-|No full subtitles in German.|tried=German
        subs.fallback|2|Nothing in German, so subtitle #2 (English partial) is shown: partial subtitles in Languages for subtitles.|index=2;kind=partial;name=English;tried=German
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English partial (#2): nothing in German, so a fallback.
        """,
        """
        v/fallback-full-in-backup
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.skipped.language|-|No usable German subtitles.|language=de;name=German
        subs.nothing|-|No full subtitles in German.|tried=German
        subs.fallback|2|Nothing in German, so subtitle #2 (English full) is shown: full subtitles in a backup language.|index=2;kind=full;name=English;tried=German
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): nothing in German, so a fallback.
        """,
        """
        v/fallback-unlabelled-forced
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (English).|index=1;kind=FirstTrack;name=English;source=your everyday settings;step=1
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: partial (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=partial
        subs.skipped.language|-|No usable English subtitles.|language=en;name=English
        subs.fallback|2|Nothing in English, so subtitle #2 (forced, no language tag) is shown: a forced track with no language tag.|index=2;kind=forced;name=an unknown language;tried=English
        => Audio: English (#1): your everyday settings, step 1. Subtitles: forced, no language tag (#2): nothing in English, so a fallback.
        """,
        """
        v/device-audio-chosen
        audio.step.matched|1|Step 1 (English) of your everyday settings matched audio #1 (English).|index=1;kind=Language;name=English;source=your everyday settings;step=1
        audio.tiebreak.device|1|Audio #1 (English) was chosen over #2 because this app can play it without converting.|index=1;name=English;other=2
        audio.understood|1|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#1): your everyday settings, step 1; this app can play it without converting. Subtitles: off (English is in My languages).
        """,
        """
        v/device-audio-unchecked
        audio.step.matched|2|Step 1 (English) of your everyday settings matched audio #2 (English).|index=2;kind=Language;name=English;source=your everyday settings;step=1
        audio.tiebreak.deviceunchecked|2|Audio #2 and #1 match your preferences equally; which of them this app can play without converting is checked when playback starts.|index=2;others=1
        audio.understood|2|English is in My languages.|name=English
        subs.want|-|Subtitles wanted: off (your setting when the audio is in My languages).|audio=English;reason=understood;understood=true;want=off
        subs.off|-|Subtitles are off because English is in My languages.|
        => Audio: English (#2): your everyday settings, step 1; checked against the app when playback starts. Subtitles: off (English is in My languages).
        """,
        """
        v/device-subtitle-chosen
        audio.step.matched|1|Step 1 (the first track) of your everyday settings matched audio #1 (Japanese).|index=1;kind=FirstTrack;name=Japanese;source=your everyday settings;step=1
        audio.notunderstood|1|Japanese is outside My languages.|name=Japanese
        subs.want|-|Subtitles wanted: full (your setting when the audio is outside My languages).|audio=Japanese;reason=notUnderstood;understood=false;want=full
        subs.matched|3|Subtitle #3 (English full) is the best match in English.|coverage=identified;firstName=English;index=3;kind=full;language=en;name=English;position=1
        subs.device|3|Subtitle #3 (English full) was chosen over #2 because this app can show it without burning it into the picture.|index=3;kind=full;name=English;other=2
        => Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): Japanese is outside My languages; this app can show it without burning it in.
        """,
    };
}
