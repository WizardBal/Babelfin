using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Compat;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>
/// Jellyfin's configuration update overwrites every field, so the remember-flags writes must send back every setting but the two flags exactly
/// as the person has them, including settings a later Jellyfin adds. Every public settable <see cref="UserConfiguration"/> property is covered by reflection.
/// </summary>
public sealed class RememberFlagsConfigurationTests
{
    private static readonly string[] Flags = { nameof(UserConfiguration.RememberAudioSelections), nameof(UserConfiguration.RememberSubtitleSelections) };

    // The settings Jellyfin 12.0-12.4 has. A package bump that adds one fails here, so the fakes' mapping (JellyfinUserModel) is reviewed.
    private static readonly string[] Known =
    {
        "AudioLanguagePreference", "PlayDefaultAudioTrack", "SubtitleLanguagePreference", "DisplayMissingEpisodes", "GroupedFolders", "SubtitleMode",
        "DisplayCollectionsView", "EnableLocalPassword", "OrderedViews", "LatestItemsExcludes", "MyMediaExcludes", "HidePlayedInLatest",
        "RememberAudioSelections", "RememberSubtitleSelections", "EnableNextEpisodeAutoPlay", "CastReceiverId",
    };

    private static IEnumerable<PropertyInfo> Settable()
        => typeof(UserConfiguration).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.SetMethod is { IsPublic: true });

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    /// <summary>A value different from <see cref="UserConfiguration"/>'s default for the property.</summary>
    private static object NonDefault(PropertyInfo property)
    {
        var defaults = new UserConfiguration();
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        object value;
        if (type == typeof(bool)) value = !(bool)property.GetValue(defaults)!;
        else if (property.Name == nameof(UserConfiguration.CastReceiverId)) value = JellyfinUserModel.CastReceivers[1];
        else if (type == typeof(string)) value = "x-" + property.Name;
        else if (type == typeof(Guid[])) value = new[] { Guid.NewGuid(), Guid.NewGuid() };
        else if (type.IsEnum) value = Enum.GetValues(type).Cast<object>().First(v => !Equals(v, property.GetValue(defaults)));
        else throw new InvalidOperationException($"UserConfiguration.{property.Name} ({type.Name}) has no test value: decide how Babelfin keeps it.");
        Assert.NotEqual(Json(property.GetValue(defaults)), Json(value));
        return value;
    }

    /// <summary>A person with every setting at a non-default value (both flags on), set where Jellyfin keeps it.</summary>
    private static (User User, Dictionary<string, object> Expected) Person()
    {
        var user = new User("Every setting", "Default", "Default") { Id = Guid.NewGuid() };
        var expected = new Dictionary<string, object>();
        foreach (var property in Settable())
        {
            var value = Flags.Contains(property.Name) ? true : NonDefault(property);
            expected[property.Name] = value;
            var list = JellyfinUserModel.PreferenceLists.FirstOrDefault(p => p.Property == property.Name);
            if (list.Property is not null)
            {
                user.SetPreference(list.Kind, (Guid[])value);
                continue;
            }

            var target = typeof(User).GetProperty(property.Name) ?? throw new InvalidOperationException("User has no " + property.Name);
            target.SetValue(user, value);
        }

        return (user, expected);
    }

    private static (IUserManager Manager, List<UserConfiguration> Posted) Jellyfin(User stored, Func<User, UserDto>? dto = null)
    {
        var posted = new List<UserConfiguration>();
        var manager = CallProxy.Create<IUserManager>((method, args) =>
        {
            if (method.Name == nameof(IUserManager.GetUserById)) return (Guid)args[0]! == stored.Id ? JellyfinUserModel.Copy(stored) : null;
            if (method.Name == nameof(IUserManager.GetUserDto)) return (dto ?? JellyfinUserModel.Dto)((User)args[0]!);
            if (method.Name == nameof(IUserManager.UpdateConfigurationAsync))
            {
                var config = (UserConfiguration)args[1]!;
                posted.Add(config);
                JellyfinUserModel.Apply(stored, config);
                return Task.CompletedTask;
            }

            return null;
        }).Proxy;
        return (manager, posted);
    }

    [Fact]
    public void EveryJellyfinUserSettingIsKnownToTheFakes()
    {
        Assert.Equal(Known.OrderBy(n => n, StringComparer.Ordinal), Settable().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ApplyAndRestoreSendEverySettingButTheTwoFlagsBackUnchanged()
    {
        var (user, expected) = Person();
        var store = new FakePersonStore();
        store.Save(new PersonSettings { UserId = user.Id, HandleNextEpisode = true });
        var (manager, posted) = Jellyfin(user);
        var flags = new RememberFlags(manager, store, new ListActivityLog(), NullLogger<RememberFlags>.Instance);

        Assert.True(await flags.ApplyAsync(JellyfinUserModel.Copy(user), CancellationToken.None));
        Assert.True(await flags.RestoreAsync(JellyfinUserModel.Copy(user), CancellationToken.None));

        Assert.Equal(2, posted.Count);
        Assert.False(posted[0].RememberAudioSelections || posted[0].RememberSubtitleSelections);
        Assert.True(posted[1].RememberAudioSelections && posted[1].RememberSubtitleSelections);
        var now = JellyfinUserModel.Configuration(user);
        foreach (var property in Settable())
        {
            Assert.Equal(Json(expected[property.Name]), Json(property.GetValue(now)));
            if (Flags.Contains(property.Name)) continue;
            foreach (var config in posted) Assert.Equal(Json(expected[property.Name]), Json(property.GetValue(config)));
        }
    }

    [Fact]
    public void BuildConfigurationPassesEverySettingOfJellyfinsMappingThrough()
    {
        // Jellyfin's own mapping decides the values, also for settings Babelfin's build does not know by name.
        var mapped = new UserConfiguration();
        foreach (var property in Settable()) property.SetValue(mapped, NonDefault(property));
        var user = new User("Mapped", "Default", "Default") { Id = Guid.NewGuid(), CastReceiverId = JellyfinUserModel.CastReceivers[0] };
        var (manager, _) = Jellyfin(user, _ => new UserDto { Id = user.Id, Configuration = mapped });

        var built = RememberFlags.BuildConfiguration(manager, user, true, false);

        Assert.True(built.RememberAudioSelections);
        Assert.False(built.RememberSubtitleSelections);
        Assert.Equal(user.CastReceiverId, built.CastReceiverId);
        foreach (var property in Settable().Where(p => !Flags.Contains(p.Name) && p.Name != nameof(UserConfiguration.CastReceiverId)))
        {
            Assert.Equal(Json(property.GetValue(mapped)), Json(property.GetValue(built)));
        }
    }

    [Fact]
    public async Task AFailedMappingIsReportedAndChangesNothing()
    {
        var (user, _) = Person();
        var store = new FakePersonStore();
        store.Save(new PersonSettings { UserId = user.Id, HandleNextEpisode = true });
        var (manager, posted) = Jellyfin(user, _ => new UserDto { Id = user.Id, Configuration = null });
        var flags = new RememberFlags(manager, store, new ListActivityLog(), NullLogger<RememberFlags>.Instance);

        Assert.False(await flags.ApplyAsync(JellyfinUserModel.Copy(user), CancellationToken.None));
        Assert.Empty(posted);
        Assert.True(user.RememberAudioSelections);
    }
}
