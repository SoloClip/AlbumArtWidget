using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AlbumArtWidget;

/// <summary>Mirrors GlobalSystemMediaTransportControlsSessionPlaybackStatus, so the UI doesn't depend on WinRT types.</summary>
internal enum PlayState { Closed, Opened, Changing, Stopped, Playing, Paused }

/// <summary>Everything the widget shows about the current player, captured at one moment.</summary>
internal sealed record MediaSnapshot(
    string AppId,
    string Title,
    string Artist,
    string Album,
    PlayState State,
    bool CanPrevious,
    bool CanNext,
    bool CanPlayPause,
    bool CanSeek,
    TimeSpan Start,
    TimeSpan End,
    TimeSpan Position,
    DateTimeOffset PositionUpdatedAt,
    double Rate,
    byte[]? Thumbnail,
    int ThumbnailVersion)
{
    public bool IsPlaying => State == PlayState.Playing;

    public bool HasTimeline => End - Start > TimeSpan.FromSeconds(1);

    /// <summary>Players only report the position now and then; extrapolate from the last report while playing.</summary>
    public TimeSpan EstimatePosition(DateTimeOffset now)
    {
        TimeSpan position = Position;
        if (State == PlayState.Playing && PositionUpdatedAt.Year > 2000)
        {
            TimeSpan elapsed = now - PositionUpdatedAt;
            if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(12))
                position += TimeSpan.FromTicks((long)(elapsed.Ticks * Rate));
        }
        if (position < Start) position = Start;
        if (position > End) position = End;
        return position;
    }
}

/// <summary>
/// Follows the Windows media sessions (the same data as the volume flyout / quick settings media card)
/// and publishes a <see cref="MediaSnapshot"/> on the UI thread whenever something changes.
/// </summary>
internal sealed class MediaWatcher
{
    readonly Dispatcher _ui;
    readonly DispatcherTimer _debounce;
    readonly DispatcherTimer _poll;
    readonly DispatcherTimer _retryStart;

    // Talking to players happens on a background thread: the UI thread shares its input queue with the
    // taskbar (we are its child window), so a player that hangs must never block it. Refreshes run one at a
    // time; the fields below marked "refresh only" are touched only by that background refresh.
    volatile GlobalSystemMediaTransportControlsSessionManager? _manager;
    volatile GlobalSystemMediaTransportControlsSession? _session;
    volatile string? _preferredAppId;
    int _propertiesChanged;                   // set by MediaPropertiesChanged (any thread), consumed by the refresh
    MediaSnapshot? _last;                     // UI thread
    bool _refreshRunning, _refreshAgain;      // UI thread

    readonly record struct RefreshResult(MediaSnapshot? Snapshot, bool PickAgain, bool RecheckEmpty);

    // Apps whose session keeps reporting neither a title nor artwork (some register empty sessions).
    // Automatic mode avoids them while a session with real metadata exists. A player that is only
    // empty for a moment between tracks doesn't count: it has to stay empty for EmptyConfirmAfter.
    readonly Dictionary<string, (DateTime FirstSeen, DateTime LastSeen)> _emptySessions = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer _emptyRecheck;
    static readonly TimeSpan EmptyConfirmAfter = TimeSpan.FromSeconds(1);
    static readonly TimeSpan EmptyForgetAfter = TimeSpan.FromSeconds(20);

    // Album art cache (refresh only): only re-read the thumbnail stream when the track or its metadata changed.
    string? _thumbKey;
    byte[]? _thumbBytes;
    int _thumbVersion;
    bool _thumbDirty = true;
    int _thumbAttempts;

    /// <summary>Raised on the UI thread. Null means there is no session to show.</summary>
    public event Action<MediaSnapshot?>? Changed;

    /// <summary>AppUserModelID of the player to follow; null = automatic.</summary>
    public string? PreferredAppId
    {
        get => _preferredAppId;
        set => _preferredAppId = value;
    }

    public MediaWatcher(Dispatcher ui)
    {
        _ui = ui;

        _debounce = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(150) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            RunRefresh();
        };

        // Safety net: a few players don't raise every change event.
        _poll = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(2) };
        _poll.Tick += (_, _) => RequestRefresh();

        _emptyRecheck = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = EmptyConfirmAfter + TimeSpan.FromMilliseconds(100) };
        _emptyRecheck.Tick += (_, _) =>
        {
            _emptyRecheck.Stop();
            RequestRefresh();
        };

        _retryStart = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(5) };
        _retryStart.Tick += async (_, _) =>
        {
            _retryStart.Stop();
            await StartAsync();
        };
    }

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _retryStart.Start();
            return;
        }

        _manager.SessionsChanged += (_, _) => PostRefresh();
        _manager.CurrentSessionChanged += (_, _) => PostRefresh();
        _poll.Start();
        RequestRefresh();
    }

    /// <summary>Refresh soon; bursts of events collapse into one refresh. UI thread only.</summary>
    public void RequestRefresh()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    void PostRefresh() => _ui.BeginInvoke(new Action(RequestRefresh));

    async void RunRefresh()
    {
        if (_refreshRunning)
        {
            _refreshAgain = true;
            return;
        }

        _refreshRunning = true;
        try
        {
            do
            {
                _refreshAgain = false;
                RefreshResult result = await Task.Run(() => RefreshCoreAsync());
                if (result.RecheckEmpty)
                {
                    _emptyRecheck.Stop();
                    _emptyRecheck.Start();   // look again once the session would count as empty
                }
                if (result.PickAgain) _refreshAgain = true;
                else Publish(result.Snapshot);
            }
            while (_refreshAgain);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
        finally
        {
            _refreshRunning = false;
        }
    }

    /// <summary>Runs on a background thread (see RunRefresh).</summary>
    async Task<RefreshResult> RefreshCoreAsync()
    {
        var manager = _manager;
        if (manager == null) return new RefreshResult(null, false, false);

        if (Interlocked.Exchange(ref _propertiesChanged, 0) == 1)
        {
            _thumbDirty = true;   // artwork often arrives a moment after the title
            _thumbAttempts = 0;
        }

        var session = PickSession(manager);
        if (!ReferenceEquals(session, _session)) Attach(session);
        if (session == null) return new RefreshResult(null, false, false);

        string appId = AppIdOf(session);

        GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
        try
        {
            props = await WithTimeout(session.TryGetMediaPropertiesAsync().AsTask(), 3000);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        GlobalSystemMediaTransportControlsSessionPlaybackInfo? info = null;
        GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline = null;
        try { info = session.GetPlaybackInfo(); } catch { }
        try { timeline = session.GetTimelineProperties(); } catch { }

        string title = props?.Title ?? "";
        string artist = props?.Artist ?? "";
        string album = props?.AlbumTitle ?? "";
        if (artist.Length == 0) artist = props?.AlbumArtist ?? "";

        string trackKey = string.Join('\u001F', appId, title, artist, album);
        bool trackChanged = trackKey != _thumbKey;
        if (trackChanged)
        {
            _thumbKey = trackKey;
            _thumbDirty = true;
            _thumbAttempts = 0;
        }

        if (_thumbDirty && _thumbAttempts < 5)
        {
            _thumbAttempts++;
            byte[]? bytes = props?.Thumbnail is { } thumbnail ? await ReadThumbnailAsync(thumbnail) : null;
            if (bytes != null)
            {
                _thumbDirty = false;
                if (_thumbBytes == null || !bytes.AsSpan().SequenceEqual(_thumbBytes))
                {
                    _thumbBytes = bytes;
                    _thumbVersion++;
                }
            }
            else if (trackChanged && _thumbBytes != null)
            {
                // New track without (readable) artwork yet: don't keep showing the previous cover.
                _thumbBytes = null;
                _thumbVersion++;
            }
        }

        // A session with nothing to show: once it has stayed empty for a moment, automatic mode picks again without it.
        bool recheckEmpty = false;
        if (title.Length == 0 && _thumbBytes == null)
        {
            DateTime now = DateTime.UtcNow;
            bool wasConfirmed = IsRecentlyEmpty(appId);
            if (_emptySessions.TryGetValue(appId, out var seen) && now - seen.LastSeen < EmptyForgetAfter)
            {
                _emptySessions[appId] = (seen.FirstSeen, now);
            }
            else
            {
                _emptySessions[appId] = (now, now);
                recheckEmpty = true;
            }

            if (!wasConfirmed && IsRecentlyEmpty(appId) && PreferredAppId == null)
                return new RefreshResult(null, true, recheckEmpty);
        }
        else
        {
            _emptySessions.Remove(appId);
        }

        var controls = info?.Controls;
        double? rate = info?.PlaybackRate;
        var snapshot = new MediaSnapshot(
            AppId: appId,
            Title: title,
            Artist: artist,
            Album: album,
            State: MapState(info?.PlaybackStatus),
            CanPrevious: controls?.IsPreviousEnabled ?? false,
            CanNext: controls?.IsNextEnabled ?? false,
            CanPlayPause: controls != null && (controls.IsPlayPauseToggleEnabled || controls.IsPlayEnabled || controls.IsPauseEnabled),
            CanSeek: controls?.IsPlaybackPositionEnabled ?? false,
            Start: timeline?.StartTime ?? TimeSpan.Zero,
            End: timeline?.EndTime ?? TimeSpan.Zero,
            Position: timeline?.Position ?? TimeSpan.Zero,
            PositionUpdatedAt: timeline?.LastUpdatedTime ?? default,
            Rate: rate is double r && r > 0 && double.IsFinite(r) ? r : 1.0,
            Thumbnail: _thumbBytes,
            ThumbnailVersion: _thumbVersion);
        return new RefreshResult(snapshot, false, recheckEmpty);
    }

    /// <summary>UI thread.</summary>
    void Publish(MediaSnapshot? snapshot)
    {
        _last = snapshot;
        Changed?.Invoke(snapshot);
    }

    /// <summary>
    /// Automatic mode: the system's current session if it is playing, otherwise any playing session
    /// (sticking with the one already shown), otherwise the last one shown. Sessions that recently had
    /// no metadata only win when there is nothing else.
    /// </summary>
    GlobalSystemMediaTransportControlsSession? PickSession(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return null;
        }

        if (PreferredAppId is { } wanted)
            return sessions.FirstOrDefault(s => string.Equals(AppIdOf(s), wanted, StringComparison.OrdinalIgnoreCase));

        bool HasContent(GlobalSystemMediaTransportControlsSession s) => !IsRecentlyEmpty(AppIdOf(s));
        bool IsPlaying(GlobalSystemMediaTransportControlsSession s) => StateOf(s) == PlayState.Playing;

        GlobalSystemMediaTransportControlsSession? current = null;
        try { current = manager.GetCurrentSession(); } catch { }
        if (current != null && IsPlaying(current) && HasContent(current)) return current;

        string? shownId = _session is { } shownSession ? AppIdOf(shownSession) : null;
        var shown = shownId == null ? null : sessions.FirstOrDefault(s => AppIdOf(s) == shownId);
        if (shown != null && IsPlaying(shown) && HasContent(shown)) return shown;

        var playing = sessions.FirstOrDefault(s => IsPlaying(s) && HasContent(s));
        if (playing != null) return playing;

        if (shown != null && HasContent(shown)) return shown;
        if (current != null && HasContent(current)) return current;
        return sessions.FirstOrDefault(HasContent) ?? shown ?? current ?? (sessions.Count > 0 ? sessions[0] : null);
    }

    bool IsRecentlyEmpty(string appId) =>
        _emptySessions.TryGetValue(appId, out var seen)
        && DateTime.UtcNow - seen.LastSeen < EmptyForgetAfter
        && seen.LastSeen - seen.FirstSeen >= EmptyConfirmAfter;

    void Attach(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_session != null)
        {
            try
            {
                _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }
            catch
            {
                // The player may already be gone.
            }
        }

        _session = session;
        if (session == null) return;

        try
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    // Session events arrive on background threads.

    void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        Interlocked.Exchange(ref _propertiesChanged, 1);   // the refresh re-reads the artwork
        PostRefresh();
    }

    void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) => PostRefresh();

    /// <summary>Position updates can be frequent, so they skip the full metadata refresh.</summary>
    void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        try
        {
            string appId = AppIdOf(sender);
            var t = sender.GetTimelineProperties();
            TimeSpan start = t.StartTime, end = t.EndTime, position = t.Position;
            DateTimeOffset updated = t.LastUpdatedTime;
            _ui.BeginInvoke(new Action(() =>
            {
                if (_last != null && _last.AppId == appId)
                    Publish(_last with { Start = start, End = end, Position = position, PositionUpdatedAt = updated });
            }));
        }
        catch
        {
            // Ignore; the next full refresh will catch up.
        }
    }

    // ---- Commands (sent from a background thread, see the note at the top of the class) ----

    public void TogglePlayPause() => RunCommand(async session =>
    {
        var info = session.GetPlaybackInfo();
        if (info.Controls.IsPlayPauseToggleEnabled) await session.TryTogglePlayPauseAsync();
        else if (info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) await session.TryPauseAsync();
        else await session.TryPlayAsync();
    });

    public void SkipNext() => RunCommand(async session => await session.TrySkipNextAsync());

    public void SkipPrevious() => RunCommand(async session => await session.TrySkipPreviousAsync());

    public void Seek(TimeSpan position) => RunCommand(async session => await session.TryChangePlaybackPositionAsync(position.Ticks));

    void RunCommand(Func<GlobalSystemMediaTransportControlsSession, Task> command)
    {
        var session = _session;
        if (session == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await command(session);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
            PostRefresh();
        });
    }

    /// <summary>Players that currently have a media session, for the right-click menu (empty if they don't answer quickly).</summary>
    public async Task<IReadOnlyList<(string AppId, bool Playing)>> ListSessionsAsync()
    {
        var manager = _manager;
        if (manager == null) return Array.Empty<(string AppId, bool Playing)>();

        var work = Task.Run(() => ListSessions(manager));
        if (await Task.WhenAny(work, Task.Delay(1500)) == work) return await work;
        return Array.Empty<(string AppId, bool Playing)>();
    }

    static List<(string AppId, bool Playing)> ListSessions(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var result = new List<(string AppId, bool Playing)>();
        try
        {
            foreach (var session in manager.GetSessions())
            {
                string id = AppIdOf(session);
                if (id.Length == 0 || result.Exists(r => string.Equals(r.AppId, id, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add((id, StateOf(session) == PlayState.Playing));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
        return result;
    }

    /// <summary>Turns an AppUserModelID into something readable (e.g. "Finamp", "Google Chrome").</summary>
    public static string FriendlyName(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return "未知的播放器";

        string name = appId;
        int bang = name.IndexOf('!');
        if (bang > 0)
        {
            name = name[..bang];                         // PackageFamilyName!App → PackageFamilyName
            int underscore = name.LastIndexOf('_');
            if (underscore > 0) name = name[..underscore];  // Name_publisherhash → Name
        }
        int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        string lower = name.ToLowerInvariant();
        if (lower.Contains("finamp")) return "Finamp";
        if (lower.Contains("jellyfin")) return "Jellyfin";
        if (lower == "chrome" || lower.StartsWith("chrome.", StringComparison.Ordinal)) return "Google Chrome";
        if (lower == "msedge") return "Microsoft Edge";
        if (lower == "308046b0af4a39cb" || lower.StartsWith("firefox", StringComparison.Ordinal)) return "Firefox";
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("zunemusic")) return "媒體播放器";
        return name;
    }

    // ---- Helpers ----

    static string AppIdOf(GlobalSystemMediaTransportControlsSession session)
    {
        try { return session.SourceAppUserModelId ?? ""; }
        catch { return ""; }
    }

    static PlayState StateOf(GlobalSystemMediaTransportControlsSession session)
    {
        try { return MapState(session.GetPlaybackInfo().PlaybackStatus); }
        catch { return PlayState.Closed; }
    }

    static PlayState MapState(GlobalSystemMediaTransportControlsSessionPlaybackStatus? status) => status switch
    {
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened => PlayState.Opened,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing => PlayState.Changing,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => PlayState.Stopped,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlayState.Playing,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlayState.Paused,
        _ => PlayState.Closed,
    };

    static async Task<T?> WithTimeout<T>(Task<T> task, int milliseconds) where T : class
    {
        if (await Task.WhenAny(task, Task.Delay(milliseconds)) == task) return await task;
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // observe a late failure
        return null;
    }

    static async Task<byte[]?> ReadThumbnailAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            var openTask = reference.OpenReadAsync().AsTask();
            var stream = await WithTimeout(openTask, 3000);
            if (stream == null)
            {
                _ = openTask.ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose();
                }, TaskScheduler.Default);
                return null;
            }

            using (stream)
            {
                const int MaxBytes = 20 * 1024 * 1024;
                ulong size = stream.Size;   // some players report 0 here, so read until the stream ends
                if (size > MaxBytes) return null;

                using var input = stream.GetInputStreamAt(0);
                using var reader = new DataReader(input) { InputStreamOptions = InputStreamOptions.Partial };
                using var buffer = new MemoryStream(size > 0 ? (int)size : 64 * 1024);
                uint request = size > 0 ? (uint)Math.Min(size, 1024 * 1024) : 64 * 1024;
                while (buffer.Length < MaxBytes)
                {
                    uint loaded = await reader.LoadAsync(request);
                    if (loaded == 0) break;
                    var chunk = new byte[loaded];
                    reader.ReadBytes(chunk);
                    buffer.Write(chunk, 0, chunk.Length);
                }
                return buffer.Length > 0 ? buffer.ToArray() : null;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return null;
        }
    }
}
