using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using MediaBrowser.Model.Dto;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Playback;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Library;

/// <summary>
/// What a recorded decision led to.
/// </summary>
public enum DecisionOutcome
{
    /// <summary>The decider had nothing to say; Jellyfin's choice stands.</summary>
    PassedThrough,

    /// <summary>Dry run: the choice was logged, not applied.</summary>
    DryRun,

    /// <summary>The choice was written into the media source.</summary>
    Applied,
}

/// <summary>
/// One served response recorded for a person, item, source, device and app within the 30-minute served window.
/// </summary>
/// <param name="At">When the response was served (UTC).</param>
/// <param name="AudioIndex">The audio index the response returned.</param>
/// <param name="SubtitleIndex">The subtitle index the response returned.</param>
/// <param name="LayoutFingerprint">The stream layout fingerprint (<see cref="PlayStreams.FingerprintOf(MediaSourceInfo)"/>), or null.</param>
public sealed record ServedEntry(DateTime At, int? AudioIndex, int? SubtitleIndex, int? LayoutFingerprint);

/// <summary>
/// The last decision made for one person, item and media source.
/// </summary>
/// <param name="At">When it was made (UTC).</param>
/// <param name="JellyfinAudioIndex">Jellyfin's own audio index.</param>
/// <param name="JellyfinSubtitleIndex">Jellyfin's own subtitle index.</param>
/// <param name="Decision">Babelfin's decision, or null when it had nothing to say.</param>
/// <param name="Outcome">What happened to it.</param>
/// <param name="PreviousServedAt">For a served record, when the same person, item, source, device and app were last served before this response within the 30-minute served window; otherwise null.</param>
/// <param name="PreviousServedAudio">For a served record with <paramref name="PreviousServedAt"/>, the audio index that previous serve returned.</param>
/// <param name="PreviousServedSubtitle">For a served record with <paramref name="PreviousServedAt"/>, the subtitle index that previous serve returned.</param>
/// <param name="LayoutFingerprint">For a served record with streams, the stream layout fingerprint of the served source; otherwise null.</param>
/// <param name="PreviousServedLayout">For a served record with <paramref name="PreviousServedAt"/>, the stream layout fingerprint that previous serve had; otherwise null.</param>
/// <param name="RecentServes">For a served record, up to the most recent serves within the 30-minute served window (newest first); otherwise null.</param>
public sealed record DecisionRecord(
    DateTime At,
    int? JellyfinAudioIndex,
    int? JellyfinSubtitleIndex,
    TrackDecision? Decision,
    DecisionOutcome Outcome,
    DateTime? PreviousServedAt = null,
    int? PreviousServedAudio = null,
    int? PreviousServedSubtitle = null,
    int? LayoutFingerprint = null,
    int? PreviousServedLayout = null,
    IReadOnlyList<ServedEntry>? RecentServes = null)
{
    /// <summary>Gets the record as a device-free view shows it: with the decision made without the app's limits when they changed it.</summary>
    /// <returns>A copy holding <see cref="TrackDecision.DeviceFree"/>, or this record when the app's limits changed nothing.</returns>
    public DecisionRecord DeviceFreeView() => Decision?.DeviceFree is { } free ? this with { Decision = free } : this;
}

/// <summary>
/// Counters and recent decisions of the <see cref="BabelfinMediaSourceProxy"/>, whether Jellyfin really uses it, and the Jellyfin
/// members found missing at startup. Thread-safe.
/// </summary>
public sealed class DecoratorStats
{
    private const int WrapUnknown = 0;
    private const int WrapConfirmed = 1;
    private const int WrapMissing = 2;

    /// <summary>The most decisions kept for Explain.</summary>
    public const int DecisionCacheCap = 2000;

    // QueryResult -> Items -> BaseItemDto -> MediaSources -> MediaSourceInfo is depth 4; this only stops a self-referencing envelope.
    private const int MaxResponseDepth = 16;

    // Bounded history of recent serves per key so rapid pre-fetches right before PlaybackInfo do not evict the earlier picker serve.
    private const int MaxRecentServes = 6;

    private static readonly ConcurrentDictionary<Type, ResponseShape> Shapes = new();

    private readonly object _decisionTrimGate = new();
    private int _decisionCount;
    private int _servedCount;

    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId, string SourceId), DecisionRecord> _decisions = new();

    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId, string SourceId, string DeviceId, string Client), DecisionRecord> _served = new();
    private readonly ConditionalWeakTable<MediaSourceInfo, SourceDecision> _sources = new();
    private readonly Func<DateTime> _clock;
    private readonly object _servedGate = new();
    private DateTime _lastServedSweep;

    /// <summary>Initializes counters with the system UTC clock.</summary>
    public DecoratorStats() : this(() => DateTime.UtcNow) { }

    /// <summary>Initializes counters with a testable UTC clock.</summary>
    public DecoratorStats(Func<DateTime> clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    private sealed record SourceDecision(Guid UserId, Guid ItemId, DecisionRecord Record);

    private long _staticCalls;
    private long _playbackCalls;
    private long _setDefaultsCalls;
    private long _applied;
    private long _dryRun;
    private long _passedThrough;
    private long _errors;
    private volatile bool _registered;
    private volatile string _innerTypeName = string.Empty;

    // Whether Jellyfin hands out Babelfin's wrapper: unknown until checked. The check runs on the first read of Wrapped once
    // Babelfin's factory has run, and again after the host has started; _wrapGate serialises it and the two log flags below.
    private readonly object _wrapGate = new();
    private int _wrapState;
    private Func<object?>? _resolveManager;
    private ILogger? _wrapLogger;
    private bool _wrappedLogged;
    private bool _replacedLogged;

    private readonly object _problemGate = new();
    private string[] _contractProblems = Array.Empty<string>();

    /// <summary>Gets a value indicating whether Babelfin's registration replaced Jellyfin's media source manager registration.
    /// Whether Jellyfin then hands out Babelfin's wrapper is <see cref="Wrapped"/>.</summary>
    public bool Registered => _registered;

    /// <summary>
    /// Gets a value indicating whether the media source manager Jellyfin hands out is Babelfin's wrapper or wraps it. Checked when first
    /// read after Babelfin's wrapper was created, and after the host has started; false before either, and when another component
    /// registered its own manager without keeping Babelfin's wrapper. Never throws.
    /// </summary>
    public bool Wrapped
    {
        get
        {
            var state = Volatile.Read(ref _wrapState);
            if (state == WrapUnknown && Volatile.Read(ref _resolveManager) is { } resolve)
            {
                try
                {
                    lock (_wrapGate)
                    {
                        if (Volatile.Read(ref _wrapState) == WrapUnknown)
                        {
                            VerifyWrappedLocked(resolve, _wrapLogger);
                        }
                    }
                }
                catch (Exception)
                {
                    // The container may be gone (disposed) or still building: stay unknown and check on a later read.
                }

                state = Volatile.Read(ref _wrapState);
            }

            return state == WrapConfirmed;
        }
    }

    /// <summary>Gets the type name of the wrapped implementation.</summary>
    public string InnerTypeName => _innerTypeName;

    /// <summary>Gets the Jellyfin members Babelfin finds by name that the running server lacks, each with the Babelfin feature that is
    /// off because of it. Empty when all is well.</summary>
    public IReadOnlyList<string> ContractProblems => Volatile.Read(ref _contractProblems);

    /// <summary>Gets the number of GetStaticMediaSources calls with a user.</summary>
    public long StaticCalls => Interlocked.Read(ref _staticCalls);

    /// <summary>Gets the number of GetPlaybackMediaSources calls with a user.</summary>
    public long PlaybackCalls => Interlocked.Read(ref _playbackCalls);

    /// <summary>Gets the number of SetDefaultAudioAndSubtitleStreamIndices calls.</summary>
    public long SetDefaultsCalls => Interlocked.Read(ref _setDefaultsCalls);

    /// <summary>Gets the number of sources Babelfin changed.</summary>
    public long Applied => Interlocked.Read(ref _applied);

    /// <summary>Gets the number of dry-run decisions.</summary>
    public long DryRun => Interlocked.Read(ref _dryRun);

    /// <summary>Gets the number of sources left as Jellyfin made them.</summary>
    public long PassedThrough => Interlocked.Read(ref _passedThrough);

    /// <summary>Gets the number of errors caught.</summary>
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>Gets the number of decisions held for Explain.</summary>
    public int DecisionCount => _decisions.Count;

    /// <summary>Records that Babelfin's registration replaced the media source manager registration. Says nothing about whether
    /// Jellyfin uses it: another plugin may register its own manager later (see <see cref="Wrapped"/>).</summary>
    /// <param name="innerTypeName">The wrapped implementation's type name.</param>
    public void MarkRegistered(string innerTypeName)
    {
        _innerTypeName = innerTypeName ?? string.Empty;
        _registered = true;
    }

    /// <summary>
    /// Arms the check behind <see cref="Wrapped"/>: called when Babelfin's wrapper has been created, so the container can answer
    /// which manager it hands out.
    /// </summary>
    /// <param name="resolveManager">Resolves the media source manager from the server's services.</param>
    /// <param name="logger">Logs the outcome once.</param>
    internal void ArmWrapCheck(Func<object?> resolveManager, ILogger? logger)
    {
        _wrapLogger = logger;
        Volatile.Write(ref _resolveManager, resolveManager);
    }

    /// <summary>
    /// Resolves the media source manager and records whether Babelfin's wrapper is in its chain (see
    /// <see cref="MediaSourceChain.ContainsBabelfin"/>). Logs "wrapped" once, or once a warning naming the type that replaced it.
    /// Exceptions from <paramref name="resolveManager"/> propagate.
    /// </summary>
    /// <param name="resolveManager">Resolves the media source manager from the server's services.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>True when Jellyfin hands out Babelfin's wrapper.</returns>
    internal bool VerifyWrapped(Func<object?> resolveManager, ILogger? logger)
    {
        lock (_wrapGate)
        {
            return VerifyWrappedLocked(resolveManager, logger);
        }
    }

    /// <summary>Records that Babelfin's wrapper couldn't be created (its factory already logged why): not wrapped, and no warning
    /// about another component.</summary>
    internal void MarkWrapFailed()
    {
        // No lock: this runs inside the container's factory, which a startup check holding _wrapGate may be waiting for.
        Volatile.Write(ref _replacedLogged, true);
        Volatile.Write(ref _wrapState, WrapMissing);
    }

    /// <summary>Adds a problem to <see cref="ContractProblems"/> unless it is already listed.</summary>
    /// <param name="problem">The Jellyfin member and the Babelfin feature that is off because of it.</param>
    /// <returns>True when it was added; false when it was already listed.</returns>
    internal bool AddContractProblem(string problem)
    {
        lock (_problemGate)
        {
            var current = _contractProblems;
            if (Array.IndexOf(current, problem) >= 0)
            {
                return false;
            }

            var next = new string[current.Length + 1];
            current.CopyTo(next, 0);
            next[^1] = problem;
            Volatile.Write(ref _contractProblems, next);
            return true;
        }
    }

    private bool VerifyWrappedLocked(Func<object?> resolveManager, ILogger? logger)
    {
        if (!_registered)
        {
            // Nothing was registered to wrap; the startup filter already warned about that.
            Volatile.Write(ref _wrapState, WrapMissing);
            return false;
        }

        var resolved = resolveManager();
        var wrapped = MediaSourceChain.ContainsBabelfin(resolved);
        Volatile.Write(ref _wrapState, wrapped ? WrapConfirmed : WrapMissing);
        if (wrapped && !_wrappedLogged && logger is not null)
        {
            _wrappedLogged = true;
            logger.LogInformation("[Babelfin] Media source manager wrapped ({Inner})", _innerTypeName);
        }
        else if (!wrapped && !_replacedLogged && logger is not null)
        {
            _replacedLogged = true;
            logger.LogWarning(
                "[Babelfin] Another component replaced Jellyfin's media source manager with {Type} without keeping Babelfin's wrapper; Babelfin cannot choose default tracks until that is resolved",
                resolved?.GetType().FullName ?? "nothing");
        }

        return wrapped;
    }

    /// <summary>Counts a GetStaticMediaSources call.</summary>
    public void CountStatic() => Interlocked.Increment(ref _staticCalls);

    /// <summary>Counts a GetPlaybackMediaSources call.</summary>
    public void CountPlayback() => Interlocked.Increment(ref _playbackCalls);

    /// <summary>Counts a SetDefaultAudioAndSubtitleStreamIndices call.</summary>
    public void CountSetDefaults() => Interlocked.Increment(ref _setDefaultsCalls);

    /// <summary>Counts an error.</summary>
    public void CountError() => Interlocked.Increment(ref _errors);

    /// <summary>
    /// Counts and stores a decision.
    /// </summary>
    /// <param name="userId">The person.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="sourceId">The media source id.</param>
    /// <param name="record">The decision.</param>
    public void Record(Guid userId, Guid itemId, string? sourceId, DecisionRecord record, MediaSourceInfo? source = null)
    {
        switch (record.Outcome)
        {
            case DecisionOutcome.Applied:
                Interlocked.Increment(ref _applied);
                break;
            case DecisionOutcome.DryRun:
                Interlocked.Increment(ref _dryRun);
                break;
            default:
                Interlocked.Increment(ref _passedThrough);
                break;
        }

        // ConcurrentDictionary.Count takes every bucket lock; this runs per media source of every response, so keep our own count.
        if (Volatile.Read(ref _decisionCount) >= DecisionCacheCap)
        {
            TrimDecisions();
        }

        var decisionKey = (userId, itemId, Normalize(sourceId));
        while (true)
        {
            if (_decisions.TryGetValue(decisionKey, out var current))
            {
                if (_decisions.TryUpdate(decisionKey, record, current))
                {
                    break;
                }
            }
            else if (_decisions.TryAdd(decisionKey, record))
            {
                Interlocked.Increment(ref _decisionCount);
                break;
            }
        }

        if (source is not null)
        {
            _sources.AddOrUpdate(source, new SourceDecision(userId, itemId, record));
        }
    }

    // Bounded: drop the oldest entries until the cache is a tenth below the cap. One thread trims at a time; the others carry on,
    // so the cache can exceed the cap by what they add during one trim, and the next write after it trims all of that back.
    private void TrimDecisions()
    {
        var lockTaken = false;
        try
        {
            Monitor.TryEnter(_decisionTrimGate, ref lockTaken);
            if (!lockTaken)
            {
                return;
            }

            var count = Volatile.Read(ref _decisionCount);
            if (count < DecisionCacheCap)
            {
                return;
            }

            // ToArray takes a snapshot under the dictionary's locks. LINQ on the dictionary itself reads Count and then copies,
            // which throws when another thread adds an entry in between. Everything above the cap goes as well as a tenth of it:
            // a fixed batch fell behind while other threads kept adding during the trim.
            var excess = count - DecisionCacheCap + (DecisionCacheCap / 10);
            foreach (var key in _decisions.ToArray().OrderBy(p => p.Value.At).Take(excess).Select(p => p.Key).ToList())
            {
                if (_decisions.TryRemove(key, out _))
                {
                    Interlocked.Decrement(ref _decisionCount);
                }
            }
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(_decisionTrimGate);
            }
        }
    }

    /// <summary>
    /// Gets the last decision for a person, item and media source.
    /// </summary>
    /// <param name="userId">The person.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="sourceId">The media source id.</param>
    /// <returns>The decision, or null when none is recorded.</returns>
    public DecisionRecord? GetDecision(Guid userId, Guid itemId, string? sourceId)
        => _decisions.TryGetValue((userId, itemId, Normalize(sourceId)), out var record) ? record : null;

    /// <summary>
    /// Gets the decision recorded with this very media source object. Another request (another app's, say) may since have recorded a
    /// decision for the same person, item and source id; this one stays the decision made for this object.
    /// </summary>
    /// <param name="source">The media source object passed to <see cref="Record"/>.</param>
    /// <returns>The decision, or null when none was recorded with this object.</returns>
    internal DecisionRecord? DecisionFor(MediaSourceInfo source) => _sources.TryGetValue(source, out var d) ? d.Record : null;

    /// <summary>Records only sources included in an actual successful response. Internal/simulator lookups alone never call this.
    /// Runs after every MVC action, so it never enumerates a lazily evaluated sequence (that would run the controller's projection a
    /// second time) and never throws.</summary>
    public void RecordResponse(Guid userId, object? value, string? deviceId = null, string? client = null)
    {
        if (value is null || userId == Guid.Empty || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(client))
        {
            return;
        }

        try
        {
            Walk(userId, value, deviceId, client, 0);
        }
        catch (Exception)
        {
            // Noting what was served is best effort; the response itself is already on its way.
        }
    }

    private void Walk(Guid userId, object? value, string deviceId, string client, int depth)
    {
        if (value is null || depth > MaxResponseDepth)
        {
            return;
        }

        if (value is MediaSourceInfo source)
        {
            NoteServed(userId, source, deviceId, client);
            return;
        }

        var shape = ShapeOf(value.GetType());
        if (shape.Kind == ResponseShapeKind.Collection)
        {
            if (value is IList list)
            {
                // Arrays and List<T>: index without allocating an enumerator.
                for (var i = 0; i < list.Count; i++)
                {
                    Walk(userId, list[i], deviceId, client, depth + 1);
                }
            }
            else
            {
                foreach (var entry in (IEnumerable)value)
                {
                    Walk(userId, entry, deviceId, client, depth + 1);
                }
            }

            return;
        }

        // Jellyfin's item/list and PlaybackInfo response envelopes. Do not walk arbitrary object graphs or simulator reports.
        foreach (var getter in shape.Children)
        {
            Walk(userId, getter.Invoke(value), deviceId, client, depth + 1);
        }
    }

    private void NoteServed(Guid userId, MediaSourceInfo source, string deviceId, string client)
    {
        if (!_sources.TryGetValue(source, out var provenance) || provenance.UserId != userId)
        {
            return;
        }

        var now = _clock();
        int? layout = source.MediaStreams is { Count: > 0 } ? PlayStreams.FingerprintOf(source) : null;
        lock (_servedGate)
        {
            var cutoff = now.AddMinutes(-30);
            if (now - _lastServedSweep >= TimeSpan.FromMinutes(1))
            {
                foreach (var expired in _served.Where(p => p.Value.At <= cutoff).Select(p => p.Key).ToList())
                {
                    if (_served.TryRemove(expired, out _))
                    {
                        _servedCount--;
                    }
                }

                _lastServedSweep = now;
            }

            var key = (userId, provenance.ItemId, Normalize(source.Id), deviceId.Trim(), NormalizeClient(client));
            var known = _served.TryGetValue(key, out var earlier);
            if (!known && _servedCount >= DecisionCacheCap)
            {
                foreach (var oldest in _served.OrderBy(p => p.Value.At).Take(DecisionCacheCap / 10).Select(p => p.Key).ToList())
                {
                    if (_served.TryRemove(oldest, out _))
                    {
                        _servedCount--;
                    }
                }
            }

            // Keep a bounded history of recent serves (newest first): rapid fetches right before PlaybackInfo are the newest serves,
            // and walking backward past them finds the picker the person actually saw (including across rapid L1 -> L2 -> L3 rescans).
            var previous = known && earlier!.At > cutoff ? earlier : null;
            var currentEntry = new ServedEntry(now, source.DefaultAudioStreamIndex, source.DefaultSubtitleStreamIndex, layout);
            var recent = new List<ServedEntry>(MaxRecentServes) { currentEntry };
            if (previous is not null)
            {
                if (previous.RecentServes is { Count: > 0 } history)
                {
                    for (var i = 0; i < history.Count && recent.Count < MaxRecentServes; i++)
                    {
                        if (history[i].At > cutoff)
                        {
                            recent.Add(history[i]);
                        }
                    }
                }
                else
                {
                    recent.Add(new ServedEntry(previous.At, previous.JellyfinAudioIndex, previous.JellyfinSubtitleIndex, previous.LayoutFingerprint));
                }
            }

            // These are the defaults actually returned, after the controller's changes as well as ours.
            // Every change to _served happens under _servedGate, so the plain counter stays exact.
            if (!known)
            {
                _servedCount++;
            }

            _served[key] = new DecisionRecord(
                now,
                source.DefaultAudioStreamIndex,
                source.DefaultSubtitleStreamIndex,
                null,
                DecisionOutcome.PassedThrough,
                previous?.At,
                previous?.JellyfinAudioIndex,
                previous?.JellyfinSubtitleIndex,
                layout,
                previous?.LayoutFingerprint,
                recent.ToArray());
        }
    }

    private static ResponseShape ShapeOf(Type type) => Shapes.GetOrAdd(type, static t => ResponseShape.For(t));

    /// <summary>Gets what was actually served to this person on this device and app, with a hard 30-minute expiry.
    /// Missing identity never falls back to another device's picker.</summary>
    public DecisionRecord? GetServed(Guid userId, Guid itemId, string? sourceId, string? deviceId = null, string? client = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(client)) return null;
        var key = (userId, itemId, Normalize(sourceId), deviceId.Trim(), NormalizeClient(client));
        lock (_servedGate)
        {
            if (_served.TryGetValue(key, out var record) && record.At > _clock().AddMinutes(-30))
            {
                return record;
            }

            if (_served.TryRemove(key, out _))
            {
                _servedCount--;
            }

            return null;
        }
    }

    // Device IDs are opaque, case-sensitive identifiers; app names follow the config's case-insensitive comparison.
    private static string NormalizeClient(string? client) => (client ?? string.Empty).Trim().ToUpperInvariant();

    private static string Normalize(string? sourceId) => (sourceId ?? string.Empty).ToUpperInvariant();

    private enum ResponseShapeKind
    {
        Skip,
        Collection,
        Envelope,
    }

    /// <summary>How a response value of one runtime type is walked, worked out once per type.</summary>
    private sealed class ResponseShape
    {
        private static readonly string[] ChildProperties = { "MediaSources", "Items" };

        private static readonly ResponseShape SkipShape = new(ResponseShapeKind.Skip, Array.Empty<MethodInvoker>());

        private static readonly ResponseShape CollectionShape = new(ResponseShapeKind.Collection, Array.Empty<MethodInvoker>());

        private ResponseShape(ResponseShapeKind kind, MethodInvoker[] children)
        {
            Kind = kind;
            Children = children;
        }

        internal ResponseShapeKind Kind { get; }

        /// <summary>Getters of the envelope's "MediaSources" and "Items" properties.</summary>
        internal MethodInvoker[] Children { get; }

        internal static ResponseShape For(Type type)
        {
            if (type.IsValueType || type == typeof(string) || type.IsPointer)
            {
                return SkipShape;
            }

            if (typeof(IEnumerable).IsAssignableFrom(type))
            {
                // A deferred sequence (a controller's .Select(...)) would run its projection again: walk only materialised collections.
                // Elements that are values or strings can never be or hold a media source: don't box and visit each one.
                return IsMaterialised(type) && !HoldsOnlyScalars(type) ? CollectionShape : SkipShape;
            }

            var children = new List<MethodInvoker>(ChildProperties.Length);
            foreach (var name in ChildProperties)
            {
                PropertyInfo? property;
                try
                {
                    property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                }
                catch (AmbiguousMatchException)
                {
                    continue;
                }

                if (property?.GetMethod is { IsPublic: true } getter
                    && property.GetIndexParameters().Length == 0
                    && !property.PropertyType.IsValueType
                    && property.PropertyType != typeof(string))
                {
                    children.Add(MethodInvoker.Create(getter));
                }
            }

            return children.Count == 0 ? SkipShape : new ResponseShape(ResponseShapeKind.Envelope, children.ToArray());
        }

        // True when the element type is known (an array's, or the T of the only IEnumerable<T> the type implements) and is a value
        // type (enums included) or string. Non-generic or ambiguous collections are walked as before.
        private static bool HoldsOnlyScalars(Type type)
        {
            var element = type.IsArray ? type.GetElementType() : null;
            if (element is null)
            {
                foreach (var contract in type.GetInterfaces())
                {
                    if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    {
                        if (element is not null)
                        {
                            return false;
                        }

                        element = contract.GetGenericArguments()[0];
                    }
                }
            }

            return element is not null && (element.IsValueType || element == typeof(string));
        }

        private static bool IsMaterialised(Type type)
        {
            if (type.IsArray)
            {
                return true;
            }

            // LINQ's iterators are deferred even where they implement a collection interface.
            if (type.Assembly == typeof(Enumerable).Assembly)
            {
                return false;
            }

            if (typeof(ICollection).IsAssignableFrom(type))
            {
                return true;
            }

            foreach (var contract in type.GetInterfaces())
            {
                if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
