using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Babelfin.Engine.Tests.Regression;

public sealed partial class PlaybackBoundaryAdversarialTests
{
    private readonly ITestOutputHelper _preparationOutput;
    public PlaybackBoundaryAdversarialTests(ITestOutputHelper output) => _preparationOutput = output;

    private enum PreparationState { None, OnePrior, TwoPriors, Stopped }

    private static string RememberedAudio(Harness h)
    {
        var overrides = h.Store.TryGet(h.User.Id)!.Overrides;
        return overrides.Count == 0 || overrides[0].Manual?.Audio is null ? "none" : overrides[0].Manual!.Audio!.Language ?? "?";
    }

    // Both picks (older audio 5, French; newer audio 1, English) take their snapshot before any preparation exists (a null snapshot)
    // and park in their source lookup; meanwhile one or two requests that name no audio start later and register a preparation.
    // Property: a pick whose request started before that preparation registered is stale and never becomes memory, whatever order
    // the picks finish in, so neither the older pick nor the newer one is remembered.
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task NullSnapshotPicksAfterSequentialPreparations(int priorCount, bool visible)
    {
        using var h = PreparationHarness(visible);
        using var olderGate = new PreparationGate();
        using var newerGate = new PreparationGate();
        h.OnSourceLookup = ParkPreparation;
        var older = Task.Run(() => { _preparationGate = olderGate; return h.Request(h.First, audio: 5); });
        Assert.True(olderGate.Entered.Wait(10000));
        var newer = Task.Run(() => { _preparationGate = newerGate; return h.Request(h.First, audio: 1); });
        Assert.True(newerGate.Entered.Wait(10000));
        try
        {
            for (var i = 0; i < priorCount; i++) await h.Request(h.First);
            olderGate.Release.Set(); await older;
            newerGate.Release.Set(); await newer;
        }
        finally { olderGate.Release.Set(); newerGate.Release.Set(); }
        var remembered = RememberedAudio(h);
        _preparationOutput.WriteLine($"priorCount={priorCount} visible={visible} remembered={remembered}");
        Assert.True(remembered == "none",
            $"priorCount={priorCount} visible={visible}: a pick that started before a later preparation registered was remembered ({remembered})");
    }

    private static List<string[]> PreparationInterleavings(int count)
    {
        var results = new List<string[]>();
        void Visit(int next, List<int> open, List<string> sequence)
        {
            if (next == count && open.Count == 0) { results.Add(sequence.ToArray()); return; }
            if (next < count)
            {
                open.Add(next); sequence.Add("S" + next);
                Visit(next + 1, open, sequence);
                sequence.RemoveAt(sequence.Count - 1); open.Remove(next);
            }
            foreach (var index in open.ToList())
            {
                open.Remove(index); sequence.Add("E" + index);
                Visit(next, open, sequence);
                sequence.RemoveAt(sequence.Count - 1); open.Add(index);
            }
        }
        Visit(0, new List<int>(), new List<string>());
        return results;
    }

    // Runs one interleaving and returns what is remembered after each step (S = a request starts and parks in its source lookup,
    // E = it is released and finishes), so the caller can see every overwrite, not only the final memory.
    private async Task<string[]> RunPreparationSequence(PreparationState state, bool visible, int?[] picks, string[] sequence)
    {
        using var h = PreparationHarness(visible);
        switch (state)
        {
            case PreparationState.OnePrior: await h.Request(h.First); break;
            case PreparationState.TwoPriors: await h.Request(h.First); await h.Request(h.First); break;
            case PreparationState.Stopped:
                await h.Request(h.First); h.Report(h.First, 2, 4); h.Now = T0.AddSeconds(30);
                h.Report(h.First, 2, 4); h.Stop(h.First); h.Now = T0.AddSeconds(31); break;
        }
        h.OnSourceLookup = ParkPreparation;
        var gates = picks.Select(_ => new PreparationGate()).ToArray();
        var tasks = new Task?[picks.Length];
        var memories = new List<string>(sequence.Length);
        try
        {
            foreach (var step in sequence)
            {
                var index = step[1] - '0';
                if (step[0] == 'S')
                {
                    tasks[index] = Task.Run(() => { _preparationGate = gates[index]; return h.Request(h.First, audio: picks[index]); });
                    Assert.True(gates[index].Entered.Wait(10000));
                }
                else { gates[index].Release.Set(); await tasks[index]!; }
                memories.Add(RememberedAudio(h));
            }
            return memories.ToArray();
        }
        finally { foreach (var gate in gates) { gate.Release.Set(); gate.Dispose(); } }
    }

    // The older pick is audio 5 (French), the newer audio 1 (English); further requests name no audio. Requests start in that order
    // in every interleaving. Invariant: once the newer pick is remembered, nothing that finishes later (the older pick's request in
    // particular) puts the older pick back. Every violating interleaving is listed in the failure.
    [Fact]
    public async Task ExplorePreparationInterleavings()
    {
        const string Older = "fr", Newer = "en";
        var sets = new[] { new int?[] { 5, 1 }, new int?[] { 5, 1, null, null } };
        var violations = new List<string>();
        foreach (var picks in sets)
        {
            var newerRemembered = 0;
            foreach (var state in Enum.GetValues<PreparationState>())
            foreach (var visible in new[] { true, false })
            {
                var counts = new SortedDictionary<string, int>();
                foreach (var sequence in PreparationInterleavings(picks.Length))
                {
                    var memories = await RunPreparationSequence(state, visible, picks, sequence);
                    var newerAt = Array.IndexOf(memories, Newer);
                    if (newerAt >= 0)
                    {
                        newerRemembered++;
                        var overwrittenAt = Array.IndexOf(memories, Older, newerAt + 1);
                        if (overwrittenAt >= 0)
                        {
                            violations.Add($"requests={picks.Length} state={state} visible={visible} sequence={string.Join(" ", sequence)}: "
                                + $"{Newer} remembered after {sequence[newerAt]}, overwritten by {Older} after {sequence[overwrittenAt]}");
                        }
                    }

                    var memory = memories[^1];
                    counts[memory] = counts.GetValueOrDefault(memory) + 1;
                }
                _preparationOutput.WriteLine($"requests={picks.Length} state={state} visible={visible}: " +
                    string.Join(", ", counts.Select(pair => pair.Key + "=" + pair.Value)));
            }

            // Without this the invariant could hold only because the newer pick is never remembered at all.
            Assert.True(newerRemembered > 0, $"requests={picks.Length}: the newer pick was never remembered in any interleaving");
        }

        Assert.True(violations.Count == 0, "An older pick overwrote a newer one:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }
}
