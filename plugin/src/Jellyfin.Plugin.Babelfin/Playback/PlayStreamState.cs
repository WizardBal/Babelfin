using System;

namespace Jellyfin.Plugin.Babelfin.Playback;

/// <summary>
/// The state a <see cref="PlayRecord"/> keeps for one of its streams (audio or subtitles) during the current play.
/// <see cref="PlayRecord"/> holds one for each stream and exposes every member through its own per-stream members.
/// </summary>
/// <remarks>
/// Every member is a value or an immutable record, so <see cref="Clone"/> (a memberwise copy) never shares state with the original.
/// What is not symmetric between the two streams stays on <see cref="PlayRecord"/> (the audio observation and the subtitle reset
/// after it) or is a parameter of the method here (<see cref="TakeSettled"/>).
/// </remarks>
internal sealed class PlayStreamState
{
    private static readonly TimeSpan CommandLifetime = TimeSpan.FromSeconds(30);

    private readonly bool _subtitles;
    private int? _expected;
    private int? _choice;

    /// <summary>Initializes a new instance of the <see cref="PlayStreamState"/> class.</summary>
    /// <param name="subtitles">Whether this is the subtitle stream, whose negative indices all mean "off".</param>
    internal PlayStreamState(bool subtitles)
    {
        _subtitles = subtitles;
    }

    // The index Babelfin trusted or set, its own choice, and the last reported index. Setting either of the first two clears
    // ExpectedForApp: only the registration that sets them together can tell that the expected track is the one chosen for the app.
    internal int? Expected
    {
        get => _expected;
        set
        {
            _expected = value;
            ExpectedForApp = false;
        }
    }

    internal int? Choice
    {
        get => _choice;
        set
        {
            _choice = value;
            ExpectedForApp = false;
        }
    }

    // The expected track (equal to the choice) is the one chosen for the app's limits, which differ here from the choice without them.
    // A later PlaybackInfo of the same play, before it plays, that names it repeats what the app was given, whatever that request's own
    // verdict on the app (a retry without direct play makes its own choice the one without the app's limits).
    internal bool ExpectedForApp { get; set; }

    internal int? LastReported { get; set; }

    // The index Babelfin asked the app to switch to, and when; a command lives for 30 seconds.
    internal int? Commanded { get; set; }

    internal DateTime? CommandSentAt { get; set; }

    // The expectation last evaluated by the monitor and whether that target was actually reported.
    internal int? ReportExpected { get; set; }

    internal bool ExpectedAcknowledged { get; set; }

    // Babelfin's choice last evaluated by the monitor and whether it was actually reported.
    internal int? ReportChoice { get; set; }

    internal bool ChoiceAcknowledged { get; set; }

    // A real manual pick of this stream, its revision and its order.
    internal bool ManualChanged { get; set; }

    internal long ManualRevision { get; set; }

    internal ManualChangeOrder? ManualOrder { get; set; }

    // An in-play change waiting to settle before it is remembered.
    internal PendingTrackChange? Pending { get; set; }

    // Never correct this stream after start and never replace its index in a request: its choice is Jellyfin's own (subtitles left
    // to the video because only unlabelled tracks could fit), registered only so that a change during play is remembered.
    internal bool NoCorrection { get; set; }

    /// <summary>Whether two indices name the same track of this stream: audio compares them as they are; subtitles read every
    /// negative index, and a missing one, as "off".</summary>
    /// <param name="index">One index.</param>
    /// <param name="other">The other index.</param>
    /// <returns>True when they name the same track.</returns>
    internal bool Same(int? index, int? other) => _subtitles ? TrackIndices.Sub(index) == TrackIndices.Sub(other) : index == other;

    /// <summary>Whether a reported index is the effect of a command still in its lifetime.</summary>
    /// <param name="index">The reported index.</param>
    /// <param name="now">The time of the report (UTC).</param>
    /// <returns>True for an echo of the live command.</returns>
    internal bool IsCommandEcho(int? index, DateTime now)
        => index.HasValue && Commanded.HasValue && Same(index, Commanded) && LiveCommand(CommandSentAt, now);

    internal void ClearCommand()
    {
        Commanded = null;
        CommandSentAt = null;
    }

    internal void ExpireCommand(DateTime now)
    {
        if (CommandSentAt is { } sentAt && now - sentAt > CommandLifetime) ClearCommand();
    }

    /// <summary>Holds an in-play change until it settles. A newer change replaces the held one and keeps its starting track;
    /// a return to that track drops it.</summary>
    /// <param name="index">The track the change selected.</param>
    /// <param name="previous">The track before it, used when no change is held yet.</param>
    /// <param name="now">When it was selected (UTC).</param>
    /// <param name="order">The order in which the change was observed.</param>
    /// <returns>True when a change is held; false when the change returned to the starting track.</returns>
    internal bool Hold(int? index, int? previous, DateTime now, ManualChangeOrder order)
    {
        var from = Pending is { } held ? held.Previous : previous;
        Pending = from.HasValue && Same(index, from) ? null : new PendingTrackChange(index, from, now, order);
        return Pending is not null;
    }

    /// <summary>Takes the held change when it has settled: still the last reported track and selected for at least
    /// <see cref="PlaybackMonitor.SettlePeriod"/>. A held change whose track is no longer the last reported one is dropped.</summary>
    /// <param name="now">The time of the report or of the play's end (UTC).</param>
    /// <param name="canSettle">Whether a held change can settle now.</param>
    /// <param name="dropWhenUnreported">Whether a held change is dropped while no track of this stream was reported.</param>
    /// <param name="dropped">Set when the held change was dropped; left as it is otherwise.</param>
    /// <returns>The settled change, or null.</returns>
    internal PendingTrackChange? TakeSettled(DateTime now, bool canSettle, bool dropWhenUnreported, ref bool dropped)
    {
        if (Pending is not { } held)
        {
            return null;
        }

        if ((dropWhenUnreported && !LastReported.HasValue) || !Same(LastReported, held.Index))
        {
            Pending = null;
            dropped = true;
            return null;
        }

        if (canSettle && now - held.Since >= PlaybackMonitor.SettlePeriod)
        {
            Pending = null;
            return held;
        }

        return null;
    }

    /// <summary>Clears every field of the current play.</summary>
    internal void Reset()
    {
        ReportExpected = null;
        ExpectedAcknowledged = false;
        ReportChoice = null;
        ChoiceAcknowledged = false;
        Expected = null;
        Choice = null;
        ExpectedForApp = false;
        LastReported = null;
        ManualChanged = false;
        ManualRevision = 0;
        ManualOrder = null;
        Pending = null;
        NoCorrection = false;
        ClearCommand();
    }

    /// <summary>A copy (every member is a value or an immutable record).</summary>
    /// <returns>The copy.</returns>
    internal PlayStreamState Clone() => (PlayStreamState)MemberwiseClone();

    private static bool LiveCommand(DateTime? sentAt, DateTime now)
        => sentAt is { } sent && now >= sent && now - sent <= CommandLifetime;
}
