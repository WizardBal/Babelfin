using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// An override with neither explicit settings nor a remembered track change has no effect and is never stored, so an override list can't grow without
/// bound through entries the 500-override cap doesn't count; and a save that re-sends a long list merges it in one pass over the stored entries.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class OverrideStorageBoundTests
{
    private static readonly DateTime Now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ManualMemory Remembered() => new() { Audio = new RememberedTrack { Language = "ja", Kind = "normal" }, At = Now };

    private static ItemOverride Entry(Guid id, SettingsLayer? settings = null, ManualMemory? manual = null)
        => new() { ItemId = id.ToString("N"), Scope = OverrideScope.Title, Settings = settings ?? new SettingsLayer(), Manual = manual };

    private static SettingsLayer Explicit() => new() { Reads = new[] { "fr" } };

    [Fact]
    public void Merge_DropsBodyEntriesThatHaveNoEffect_AndKeepsOnesWhoseRememberedChangeSurvives()
    {
        var remembered = Guid.NewGuid(); var empty = Guid.NewGuid(); var explicitId = Guid.NewGuid(); var cleared = Guid.NewGuid();
        var stored = new PersonSettings { UserId = Ids.Person };
        stored.Overrides.Add(Entry(remembered, manual: Remembered()));
        stored.Overrides.Add(Entry(cleared, new SettingsLayer { AudioChain = new[] { new AudioStepSetting(AudioStepKind.VideoDefault) } }, Remembered()));
        var body = new PersonSettings
        {
            Overrides = new List<ItemOverride> { Entry(remembered), Entry(empty), Entry(explicitId, Explicit()), Entry(cleared) },
        };

        var merged = PersonDocuments.Merge(stored, body, takeLocks: false, ApiSafetyHost.Person());

        // The remembered change survives (its audio settings did not change); the entry that changes its audio settings loses it and, being empty, goes.
        Assert.Equal(new[] { remembered, explicitId }.Select(id => id.ToString("N")), merged.Overrides.Select(o => o.ItemId));
        Assert.NotNull(merged.FindOverride(remembered)!.Manual);
        Assert.Null(merged.FindOverride(empty));
        Assert.Null(merged.FindOverride(cleared));
    }

    [Fact]
    public async Task PutSettings_StoresNoneOfAListOfEmptyEntries()
    {
        var store = new ApiSafetyStore(); var user = ApiSafetyHost.Person();
        store.Inner.Save(new PersonSettings { UserId = user.Id });
        var body = new PersonSettings { Overrides = Enumerable.Range(0, 50).Select(_ => Entry(Guid.NewGuid())).ToList() };
        var library = CallProxy.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => new Movie { Id = (Guid)args[0]!, Name = "Movie" },
            "GetVirtualFolders" => new List<VirtualFolderInfo>(),
            _ => null,
        }).Proxy;
        var resolver = CallProxy.Create<IProfileResolver>((method, _) => method.Name == "Resolve" ? Ctx.Resolve(new PersonSettings(), null, Ctx.Episode()) : null).Proxy;
        var me = new MeController(library, ApiSafetyHost.Users(user), CallProxy.Create<ICollectionManager>().Proxy, store, resolver, new FakeLibraryFacts(), new FakeContextBuilder())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimsHelper.UserIdClaim, user.Id.ToString()) }, "Test")) },
            },
        };

        var response = await me.PutSettings(body, keepOverrides: false);

        Assert.IsType<OkObjectResult>(response.Result);
        Assert.Empty(store.TryGet(user.Id)!.Overrides);
    }

    [Fact]
    public void WithOverride_AnEmptyLayer_RemovesAnEntryLeftWithNothing_AndAddsNoNewOne()
    {
        var existing = Guid.NewGuid(); var fresh = Guid.NewGuid();
        var stored = new PersonSettings { UserId = Ids.Person };
        stored.Overrides.Add(Entry(existing, new SettingsLayer { AudioChain = new[] { new AudioStepSetting(AudioStepKind.VideoDefault) } }, Remembered()));

        var cleared = PersonDocuments.WithOverride(stored, existing, OverrideScope.Title, "Movie", new SettingsLayer(), Now, out var savedExisting);
        var untouched = PersonDocuments.WithOverride(stored, fresh, OverrideScope.Title, "Other", new SettingsLayer(), Now, out var savedFresh);

        Assert.NotNull(cleared);
        Assert.Empty(cleared!.Overrides);
        Assert.NotNull(savedExisting);
        Assert.True(savedExisting!.Settings.IsEmpty);
        Assert.Null(savedExisting.Manual);
        Assert.NotNull(untouched);
        Assert.Single(untouched!.Overrides);
        Assert.Null(untouched.FindOverride(fresh));
        Assert.NotNull(savedFresh);
        Assert.Single(stored.Overrides);
    }

    [Fact]
    public void WithOverride_AnEmptyLayerKeepsAnEntryWhoseRememberedChangeStays()
    {
        var id = Guid.NewGuid();
        var stored = new PersonSettings { UserId = Ids.Person };
        stored.Overrides.Add(Entry(id, manual: Remembered()));

        var copy = PersonDocuments.WithOverride(stored, id, OverrideScope.Title, "Movie", new SettingsLayer(), Now, out var saved);

        Assert.Same(saved, Assert.Single(copy!.Overrides));
        Assert.NotNull(saved!.Manual);
    }

    [Fact]
    public void WithOverride_AtTheCap_AnEmptyLayerForANewItemIsNotRefused_BecauseItStoresNothing()
    {
        var stored = new PersonSettings { UserId = Ids.Person };
        for (var i = 0; i < SettingsValidator.MaxOverrides; i++)
        {
            stored.Overrides.Add(Entry(Guid.NewGuid(), Explicit()));
        }

        var copy = PersonDocuments.WithOverride(stored, Guid.NewGuid(), OverrideScope.Title, "New", new SettingsLayer(), Now, out var saved);

        Assert.NotNull(copy);
        Assert.NotNull(saved);
        Assert.Equal(SettingsValidator.MaxOverrides, copy!.Overrides.Count);
        Assert.Null(PersonDocuments.WithOverride(stored, Guid.NewGuid(), OverrideScope.Title, "New", Explicit(), Now, out _));
    }

    // Several thousand entries re-sent against several thousand stored ones: every stored entry is matched by its id (no wall-clock assertion; the merge
    // indexes the stored entries once instead of scanning them per incoming entry).
    [Fact]
    public void Merge_OfSeveralThousandEntries_MatchesEveryStoredEntry()
    {
        const int Stored = 4000;
        var rememberedIds = Enumerable.Range(0, Stored).Select(_ => Guid.NewGuid()).ToArray();
        var stored = new PersonSettings { UserId = Ids.Person };
        foreach (var id in rememberedIds)
        {
            // Stored in the hyphenated form, so a match needs the id parsed, not compared as text.
            var entry = Entry(id, manual: Remembered());
            entry.ItemId = id.ToString("D").ToUpperInvariant();
            stored.Overrides.Add(entry);
        }

        var explicitIds = Enumerable.Range(0, 400).Select(_ => Guid.NewGuid()).ToArray();
        var body = new PersonSettings
        {
            Overrides = rememberedIds.Select(id => Entry(id))
                .Concat(Enumerable.Range(0, Stored).Select(_ => Entry(Guid.NewGuid())))
                .Concat(explicitIds.Select(id => Entry(id, Explicit())))
                .ToList(),
        };

        var merged = PersonDocuments.Merge(stored, body, takeLocks: false, ApiSafetyHost.Person());

        Assert.Equal(Stored + explicitIds.Length, merged.Overrides.Count);
        Assert.All(merged.Overrides.Take(Stored), o => Assert.NotNull(o.Manual));
        Assert.Equal(rememberedIds.Concat(explicitIds).Select(id => id.ToString("N")), merged.Overrides.Select(o => o.ItemId));
    }
}
