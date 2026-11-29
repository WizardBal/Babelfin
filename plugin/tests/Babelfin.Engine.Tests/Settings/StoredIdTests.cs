using System;
using System.Text.Json;
using Jellyfin.Plugin.Babelfin.Settings;
using Xunit;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>Id comparisons parse a stored id once and compare canonical ids as text, without changing what matches.</summary>
public class StoredIdTests
{
    private static readonly Guid Id = new("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9");

    [Theory]
    [InlineData("0a1b2c3d4e5f60718293a4b5c6d7e8f9", true)]
    [InlineData("0A1B2C3D4E5F60718293A4B5C6D7E8F9", true)]
    [InlineData("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9", true)]
    [InlineData("{0A1B2C3D-4E5F-6071-8293-A4B5C6D7E8F9}", true)]
    [InlineData("0a1b2c3d4e5f60718293a4b5c6d7e8f0", false)]
    [InlineData("0a1b2c3d4e5f60718293a4b5c6d7e8fg", false)]
    [InlineData("not an id", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SameIdMatchesEveryGuidFormatInAnyCase(string? stored, bool expected)
    {
        Assert.Equal(expected, PersonSettings.SameId(stored, Id));
        var person = new PersonSettings();
        person.Overrides.Add(new ItemOverride { ItemId = stored! });
        person.Libraries.Add(new LibraryLayer { LibraryId = stored! });
        Assert.Equal(expected, person.FindOverride(Id) is not null);
        Assert.Equal(expected, person.FindLibrary(Id) is not null);
    }

    [Fact]
    public void AReassignedIdIsComparedAgain_InTheEntryAndItsClone()
    {
        var other = Guid.NewGuid();
        var person = new PersonSettings();
        var entry = new ItemOverride { ItemId = Id.ToString("D") };
        var library = new LibraryLayer { LibraryId = Id.ToString("N") };
        person.Overrides.Add(entry);
        person.Libraries.Add(library);
        Assert.Same(entry, person.FindOverride(Id));
        Assert.Same(library, person.FindLibrary(Id));

        var copy = person.Clone();
        entry.ItemId = other.ToString("D");
        library.LibraryId = other.ToString("B");

        Assert.Null(person.FindOverride(Id));
        Assert.Same(entry, person.FindOverride(other));
        Assert.Null(person.FindLibrary(Id));
        Assert.Same(library, person.FindLibrary(other));

        // The clone was taken before the change and keeps matching its own id; changing it later is seen too.
        Assert.NotNull(copy.FindOverride(Id));
        Assert.NotNull(copy.FindLibrary(Id));
        copy.Overrides[0].ItemId = other.ToString("N");
        Assert.Null(copy.FindOverride(Id));
        Assert.NotNull(copy.FindOverride(other));
    }

    [Fact]
    public void TheStoredFormatIsUnchanged()
    {
        var person = new PersonSettings();
        person.Overrides.Add(new ItemOverride { ItemId = Id.ToString("N") });
        person.Libraries.Add(new LibraryLayer { LibraryId = Id.ToString("N") });
        Assert.NotNull(person.FindOverride(Id));
        Assert.NotNull(person.FindLibrary(Id));

        var json = JsonSerializer.Serialize(person, BabelfinJson.Options);
        using var document = JsonDocument.Parse(json);
        var entry = document.RootElement.GetProperty("overrides")[0];
        var library = document.RootElement.GetProperty("libraries")[0];
        Assert.Equal(new[] { "itemId", "scope", "settings", "updatedAt" }, Names(entry));
        Assert.Equal(new[] { "libraryId", "settings" }, Names(library));
        Assert.Equal(Id.ToString("N"), entry.GetProperty("itemId").GetString());
    }

    private static string[] Names(JsonElement element)
    {
        var names = new System.Collections.Generic.List<string>();
        foreach (var property in element.EnumerateObject())
        {
            names.Add(property.Name);
        }

        return names.ToArray();
    }
}
