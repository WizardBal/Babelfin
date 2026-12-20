using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Babelfin.Playback;

/// <summary>
/// What a play's stream indices meant when they were fixed: the audio and subtitle streams of its media source, as
/// <see cref="TrackComparer"/> describes them, plus a fingerprint of that layout. A rescan during the play (an external subtitle
/// added, for example) renumbers the source's streams, while the app keeps the numbering it started with; a settled change is
/// described against this snapshot, not against the renumbered source.
/// </summary>
/// <remarks>
/// Immutable: <see cref="PlayRecord.Clone"/> is a shallow copy and the registry hands copies out, so a snapshot is shared, never
/// changed. Only the engine tracks are kept, without external paths (nothing describes a track by its path).
/// </remarks>
public sealed class PlayStreams
{
    private readonly Track[] _tracks;

    private PlayStreams(string? sourceId, Track[] tracks, int fingerprint)
    {
        SourceId = sourceId;
        _tracks = tracks;
        Fingerprint = fingerprint;
    }

    /// <summary>Gets the media source the snapshot was taken from.</summary>
    public string? SourceId { get; }

    /// <summary>Gets a fingerprint of the stream layout (in-process only: never stored or compared across restarts).</summary>
    public int Fingerprint { get; }

    /// <summary>Gets the number of audio and subtitle streams kept.</summary>
    public int Count => _tracks.Length;

    /// <summary>Takes a snapshot of a source's audio and subtitle streams.</summary>
    /// <param name="source">The media source (null = no snapshot).</param>
    /// <returns>The snapshot, or null.</returns>
    public static PlayStreams? Of(MediaSourceInfo? source)
    {
        if (source is null)
        {
            return null;
        }

        var mapped = StreamMapper.Map(source.MediaStreams, source.Path);
        var tracks = new Track[mapped.Count];
        for (var i = 0; i < tracks.Length; i++)
        {
            // The external path is kept only for cache invalidation; the suffix in FileName is what classification reads.
            tracks[i] = mapped[i].ExternalPath is null ? mapped[i] : mapped[i] with { ExternalPath = null };
        }

        return new PlayStreams(source.Id, tracks, FingerprintOf(tracks));
    }

    /// <summary>The fingerprint of a source's current stream layout, comparable with <see cref="Fingerprint"/>.</summary>
    /// <param name="source">The media source.</param>
    /// <returns>The fingerprint.</returns>
    public static int FingerprintOf(MediaSourceInfo source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return FingerprintOf(StreamMapper.Map(source.MediaStreams, source.Path));
    }

    /// <summary>Whether the snapshot was taken from the given media source.</summary>
    /// <param name="sourceId">The media source id.</param>
    /// <returns>True for the same source.</returns>
    public bool IsFor(string? sourceId) => string.Equals(SourceId, sourceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Describes one audio or subtitle stream as it was when the snapshot was taken, as <see cref="TrackComparer.Describe"/> does for a source.</summary>
    /// <param name="index">The stream index.</param>
    /// <param name="type">The expected stream type.</param>
    /// <param name="classifier">The classifier (null = the engine's current one).</param>
    /// <returns>The descriptor, or null when the index named no such stream.</returns>
    public TrackDescriptor? Describe(int? index, TrackType type, TrackClassifier? classifier = null)
    {
        if (index is not { } wanted || wanted < 0)
        {
            return null;
        }

        classifier ??= EngineServices.Current.Classifier;
        foreach (var track in _tracks)
        {
            if (track.Index == wanted && track.Type == type)
            {
                return TrackDescriptor.From(classifier.Classify(track));
            }
        }

        return null;
    }

    // What identifies the layout: each stream's index, type, language, title, comment, external filename suffix, codec and flags, in order.
    private static int FingerprintOf(IReadOnlyList<Track> tracks)
    {
        var hash = new HashCode();
        foreach (var track in tracks)
        {
            hash.Add(track.Index);
            hash.Add(track.Type);
            hash.Add(track.Language, StringComparer.Ordinal);
            hash.Add(track.Title, StringComparer.Ordinal);
            hash.Add(track.Comment, StringComparer.Ordinal);
            hash.Add(track.FileName, StringComparer.Ordinal);
            hash.Add(track.Codec, StringComparer.Ordinal);
            hash.Add(track.IsExternal);
            hash.Add(track.IsForced);
            hash.Add(track.IsHearingImpaired);
        }

        return hash.ToHashCode();
    }
}
