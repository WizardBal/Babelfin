using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using Xunit;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>The memory scope is read from the structured origin of the Memory field, never from its human-readable label.</summary>
public sealed class MemoryOriginTests
{
    // Each origin with the label the resolver gives it and the scope the label-based lookup chose:
    // locks TitleOnly, person everyday Season, admin everyday DontRemember, person show override TitleOnly, admin show default Season.
    [Theory]
    [InlineData(SettingsOrigin.AdminLock, ProfileResolver.LockLabel, MemoryScope.TitleOnly)]
    [InlineData(SettingsOrigin.PersonEveryday, ProfileResolver.PersonEverydayLabel, MemoryScope.Season)]
    [InlineData(SettingsOrigin.AdminEveryday, ProfileResolver.AdminEverydayLabel, MemoryScope.DontRemember)]
    [InlineData(SettingsOrigin.StarterLibraryRule, StarterRules.LibraryLabel, MemoryScope.RestOfShow)]
    [InlineData(SettingsOrigin.StarterGenreRule, StarterRules.GenreLabel, MemoryScope.RestOfShow)]
    [InlineData(SettingsOrigin.BabelfinDefaults, StarterRules.DefaultsLabel, MemoryScope.RestOfShow)]
    [InlineData(SettingsOrigin.PersonOther, "your settings for this show", MemoryScope.TitleOnly)]
    [InlineData(SettingsOrigin.PersonOther, "your the admin's picks library settings", MemoryScope.TitleOnly)]
    [InlineData(SettingsOrigin.PersonOther, "your everyday settings library settings", MemoryScope.TitleOnly)]
    [InlineData(SettingsOrigin.AdminOther, "the admin's defaults for this show", MemoryScope.Season)]
    [InlineData(SettingsOrigin.AdminOther, "the admin's your picks library defaults", MemoryScope.Season)]
    [InlineData(SettingsOrigin.AdminOther, "the admin's everyday defaults library defaults", MemoryScope.Season)]
    [InlineData(SettingsOrigin.Unknown, "anything", MemoryScope.RestOfShow)]
    public void EachOriginReadsTheSameLayerAsBefore(SettingsOrigin origin, string label, MemoryScope expected)
    {
        var person = Ctx.Person();
        person.Locks.Memory = MemoryScope.TitleOnly;
        person.Everyday.Memory = MemoryScope.Season;
        person.Overrides.Add(Ctx.Override(Ids.Series, OverrideScope.Series, new SettingsLayer { Memory = MemoryScope.TitleOnly }));
        var admin = new PluginConfiguration();
        admin.Everyday.Memory = MemoryScope.DontRemember;
        admin.Titles.Add(Ctx.Title(Ids.Series, OverrideScope.Series, new SettingsLayer { Memory = MemoryScope.Season }));
        var result = Ctx.Resolve(person, admin, Ctx.Episode()) with
        {
            Sources = new Dictionary<string, string> { [SettingsFields.Memory] = label },
            Origins = new Dictionary<string, SettingsOrigin> { [SettingsFields.Memory] = origin },
        };

        Assert.Equal(expected, TrackChangeRecorder.MemoryFor(person, admin, result));
    }

    [Fact]
    public void TheLabelAloneNoLongerDecides()
    {
        var person = Ctx.Person();
        person.Everyday.Memory = MemoryScope.Season;
        var admin = new PluginConfiguration();
        admin.Everyday.Memory = MemoryScope.DontRemember;
        var result = Ctx.Resolve(person, admin, Ctx.Episode()) with
        {
            Sources = new Dictionary<string, string> { [SettingsFields.Memory] = ProfileResolver.PersonEverydayLabel },
            Origins = new Dictionary<string, SettingsOrigin> { [SettingsFields.Memory] = SettingsOrigin.AdminEveryday },
        };

        Assert.Equal(MemoryScope.DontRemember, TrackChangeRecorder.MemoryFor(person, admin, result));
    }

    // Library names become part of the label; a name that starts like another layer's label must not change which layer is read.
    [Theory]
    [InlineData("your Anime")]
    [InlineData("the admin's picks")]
    [InlineData("everyday")]
    [InlineData("Babelfin's defaults")]
    [InlineData("Your")]
    public void APersonsLibraryWithAnyNameSuppliesItsOwnMemory(string name)
    {
        var person = Ctx.Person();
        person.Everyday.Memory = MemoryScope.Season;
        person.Libraries.Add(Ctx.MyLibrary(Ids.Shows, new SettingsLayer { Memory = MemoryScope.TitleOnly }));
        var admin = new PluginConfiguration();
        admin.Everyday.Memory = MemoryScope.DontRemember;

        var result = Ctx.Resolve(person, admin, Ctx.Episode(libraryName: name, libraryId: Ids.Shows));

        Assert.Equal("your " + name + " library settings", result.Sources[SettingsFields.Memory]);
        Assert.Equal(SettingsOrigin.PersonOther, result.Origins[SettingsFields.Memory]);
        Assert.Equal(MemoryScope.TitleOnly, TrackChangeRecorder.MemoryFor(person, admin, result));
    }

    [Theory]
    [InlineData("your Anime")]
    [InlineData("the admin's picks")]
    [InlineData("everyday")]
    [InlineData("Babelfin's defaults")]
    [InlineData("Your")]
    public void TheAdminsLibraryWithAnyNameSuppliesItsOwnMemory(string name)
    {
        var person = Ctx.Person();
        var admin = new PluginConfiguration();
        admin.Everyday.Memory = MemoryScope.Season;
        admin.Libraries.Add(Ctx.TheirLibrary(Ids.Shows, new SettingsLayer { Memory = MemoryScope.DontRemember }));

        var result = Ctx.Resolve(person, admin, Ctx.Episode(libraryName: name, libraryId: Ids.Shows));

        Assert.Equal("the admin's " + name + " library defaults", result.Sources[SettingsFields.Memory]);
        Assert.Equal(SettingsOrigin.AdminOther, result.Origins[SettingsFields.Memory]);
        Assert.Equal(MemoryScope.DontRemember, TrackChangeRecorder.MemoryFor(person, admin, result));
    }

    [Fact]
    public void TheResolverRecordsAnOriginForEveryLabelledField()
    {
        var person = Ctx.Person();
        person.Locks.Format = FormatPreference.TextOnly;
        person.Overrides.Add(Ctx.Override(Ids.Series, OverrideScope.Series, new SettingsLayer { Sdh = Preference.Prefer }));
        var admin = new PluginConfiguration { Everyday = new SettingsLayer { Embedded = EmbeddedPreference.PreferExternal } };
        admin.Titles.Add(Ctx.Title(Ids.Series, OverrideScope.Series, new SettingsLayer { Memory = MemoryScope.Season }));

        var result = Ctx.Resolve(person, admin, Ctx.Episode());

        Assert.Equal(result.Sources.Keys.OrderBy(k => k), result.Origins.Keys.OrderBy(k => k));
        Assert.Equal(SettingsOrigin.AdminLock, result.Origins[SettingsFields.Format]);
        Assert.Equal(SettingsOrigin.PersonOther, result.Origins[SettingsFields.Sdh]);
        Assert.Equal(SettingsOrigin.AdminEveryday, result.Origins[SettingsFields.Embedded]);
        Assert.Equal(SettingsOrigin.PersonEveryday, result.Origins[SettingsFields.Understood]);
        Assert.Equal(SettingsOrigin.AdminOther, result.Origins[SettingsFields.Memory]);
        Assert.Equal(SettingsOrigin.BabelfinDefaults, result.Origins[SettingsFields.AudioChain]);
        Assert.Equal(MemoryScope.Season, TrackChangeRecorder.MemoryFor(person, admin, result));
    }
}
