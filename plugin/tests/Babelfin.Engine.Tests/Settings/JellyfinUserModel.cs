using System;
using System.Linq;
using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>
/// How Jellyfin 12.x's <c>UserManager</c> maps a user to the configuration the apps see (<c>GetUserDto</c>), applies a posted configuration
/// (<c>UpdateConfigurationAsync</c>: every field overwritten) and hands out users (<c>GetUserById</c>: a detached copy each time), for the
/// test fakes of <see cref="MediaBrowser.Controller.Library.IUserManager"/>. Source: Jellyfin.Server.Implementations/Users/UserManager.cs,
/// identical in v12.0 and v12.4.
/// </summary>
internal static class JellyfinUserModel
{
    /// <summary>The cast receivers the fake server knows (Jellyfin's two shipped ones); the first is what an empty choice shows.</summary>
    internal static readonly string[] CastReceivers = { "F007D354", "6F511C87" };

    /// <summary>The configuration lists Jellyfin keeps as user preferences, by configuration property name.</summary>
    internal static readonly (string Property, PreferenceKind Kind)[] PreferenceLists =
    {
        (nameof(UserConfiguration.OrderedViews), PreferenceKind.OrderedViews),
        (nameof(UserConfiguration.GroupedFolders), PreferenceKind.GroupedFolders),
        (nameof(UserConfiguration.MyMediaExcludes), PreferenceKind.MyMediaExcludes),
        (nameof(UserConfiguration.LatestItemsExcludes), PreferenceKind.LatestItemExcludes),
    };

    /// <summary>The answer of <c>GetUserDto</c>, reduced to what Babelfin reads.</summary>
    internal static UserDto Dto(User user) => new() { Id = user.Id, Name = user.Username, Configuration = Configuration(user) };

    /// <summary>The configuration as <c>GetUserDto</c> maps it.</summary>
    internal static UserConfiguration Configuration(User user) => new()
    {
        SubtitleMode = user.SubtitleMode,
        HidePlayedInLatest = user.HidePlayedInLatest,
        EnableLocalPassword = user.EnableLocalPassword,
        PlayDefaultAudioTrack = user.PlayDefaultAudioTrack,
        DisplayCollectionsView = user.DisplayCollectionsView,
        DisplayMissingEpisodes = user.DisplayMissingEpisodes,
        AudioLanguagePreference = user.AudioLanguagePreference,
        RememberAudioSelections = user.RememberAudioSelections,
        EnableNextEpisodeAutoPlay = user.EnableNextEpisodeAutoPlay,
        RememberSubtitleSelections = user.RememberSubtitleSelections,
        SubtitleLanguagePreference = user.SubtitleLanguagePreference ?? string.Empty,
        OrderedViews = user.GetPreferenceValues<Guid>(PreferenceKind.OrderedViews),
        GroupedFolders = user.GetPreferenceValues<Guid>(PreferenceKind.GroupedFolders),
        MyMediaExcludes = user.GetPreferenceValues<Guid>(PreferenceKind.MyMediaExcludes),
        LatestItemsExcludes = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes),
        CastReceiverId = string.IsNullOrEmpty(user.CastReceiverId)
            ? CastReceivers.FirstOrDefault()
            : CastReceivers.FirstOrDefault(c => string.Equals(c, user.CastReceiverId, StringComparison.Ordinal)) ?? CastReceivers.FirstOrDefault(),
    };

    /// <summary>Applies a posted configuration as <c>UpdateConfigurationAsync</c> does: every field is overwritten.</summary>
    internal static void Apply(User user, UserConfiguration config)
    {
        user.SubtitleMode = config.SubtitleMode;
        user.HidePlayedInLatest = config.HidePlayedInLatest;
        user.EnableLocalPassword = config.EnableLocalPassword;
        user.PlayDefaultAudioTrack = config.PlayDefaultAudioTrack;
        user.DisplayCollectionsView = config.DisplayCollectionsView;
        user.DisplayMissingEpisodes = config.DisplayMissingEpisodes;
        user.AudioLanguagePreference = config.AudioLanguagePreference;
        user.RememberAudioSelections = config.RememberAudioSelections;
        user.EnableNextEpisodeAutoPlay = config.EnableNextEpisodeAutoPlay;
        user.RememberSubtitleSelections = config.RememberSubtitleSelections;
        user.SubtitleLanguagePreference = config.SubtitleLanguagePreference;

        // Only set when it is passed in and exists in the server configuration.
        if (!string.IsNullOrEmpty(config.CastReceiverId) && CastReceivers.Contains(config.CastReceiverId, StringComparer.Ordinal))
        {
            user.CastReceiverId = config.CastReceiverId;
        }

        user.SetPreference(PreferenceKind.OrderedViews, config.OrderedViews);
        user.SetPreference(PreferenceKind.GroupedFolders, config.GroupedFolders);
        user.SetPreference(PreferenceKind.MyMediaExcludes, config.MyMediaExcludes);
        user.SetPreference(PreferenceKind.LatestItemExcludes, config.LatestItemsExcludes);
    }

    /// <summary>A detached copy, as <c>GetUserById</c> returns one (read with no tracking): changing it changes nothing stored.</summary>
    internal static User Copy(User user)
    {
        var copy = new User(user.Username, user.AuthenticationProviderId, user.PasswordResetProviderId);
        foreach (var property in typeof(User).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var type = property.PropertyType;
            if (property.GetIndexParameters().Length > 0 || property.SetMethod is not { IsPublic: true } || property.GetMethod is null
                || !(type.IsValueType || type == typeof(string)))
            {
                continue;
            }

            property.SetValue(copy, property.GetValue(user));
        }

        foreach (var (_, kind) in PreferenceLists)
        {
            copy.SetPreference(kind, user.GetPreferenceValues<Guid>(kind));
        }

        return copy;
    }
}
