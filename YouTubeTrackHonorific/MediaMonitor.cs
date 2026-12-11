using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Windows.Media.Control;
using static YouTubeTrackHonorific.MediaFields;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using SessionManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;

namespace YouTubeTrackHonorific;

internal sealed class MediaMonitor : IDisposable
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(3);
    private const int HistoryLimit = 32;

    private readonly CancellationTokenSource lifetime = new();
    private readonly Task worker;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Channel<Signal> signals = Channel.CreateBounded<Signal>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Dictionary<Session, Subscription> subscriptions = new();
    private readonly Queue<string> history = new();
    private MonitorView view = new("Connecting to Windows media controls…", [], []);
    private SessionView[] previousRows = [];
    private int nextSessionId;
    private int nextAppId;
    private int markerCount;
    private int disposed;

    public MediaMonitor() => worker = Task.Run(RunAsync);

    public MonitorView View => Volatile.Read(ref view);

    public void Refresh() => Post("Manual refresh");

    public void MarkFixture() => Post($"Fixture marker {Interlocked.Increment(ref markerCount)}");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        // The worker owns WinRT subscriptions. It detaches them when cancellation
        // completes without making Dalamud wait on the framework thread.
        lifetime.Cancel();
        _ = worker.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }

    private void Post(string reason, int sessionId = 0)
    {
        if (Volatile.Read(ref disposed) == 0)
            signals.Writer.TryWrite(new Signal(clock.Elapsed, reason, sessionId));
    }

    private async Task RunAsync()
    {
        var cancellation = lifetime.Token;
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            {
                Publish("Windows build 17763 or later is required.", []);
                return;
            }

            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    await ObserveAsync(cancellation).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    var status = $"Windows media controls unavailable ({DescribeError(ex)}). Retrying…";
                    if (View.Status != status)
                        Record(clock.Elapsed, status);
                    previousRows = [];
                    Publish(status, []);
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // A cancelled WinRT call can surface either a cancellation or a COM error.
        }
        finally
        {
            signals.Writer.TryComplete();
        }
    }

    private async Task ObserveAsync(CancellationToken cancellation)
    {
        SessionManager manager;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            deadline.CancelAfter(CaptureTimeout);
            manager = await SessionManager.RequestAsync().AsTask(deadline.Token).ConfigureAwait(false);
        }

        try
        {
            manager.SessionsChanged += OnSessionsChanged;
            manager.CurrentSessionChanged += OnCurrentSessionChanged;
            Record(clock.Elapsed, "Connected to Windows media controls");

            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                await CaptureAsync(manager, cancellation).ConfigureAwait(false);

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                wake.CancelAfter(ReconcileInterval);
                try
                {
                    await signals.Reader.WaitToReadAsync(wake.Token).ConfigureAwait(false);
                    // Give playback and metadata events for the same transition time to arrive.
                    await Task.Delay(100, cancellation).ConfigureAwait(false);
                    for (var index = 0; index < 64 && signals.Reader.TryRead(out var signal); index++)
                    {
                        var sessionLabel = signal.SessionId == 0 ? "" : $"S{signal.SessionId} ";
                        Record(signal.At, sessionLabel + signal.Reason);
                    }
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    // A periodic snapshot catches missed events and sleep/resume changes.
                }
            }
        }
        finally
        {
            try
            {
                try
                {
                    manager.SessionsChanged -= OnSessionsChanged;
                }
                finally
                {
                    manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                }
            }
            finally
            {
                foreach (var subscription in subscriptions.Values)
                    subscription.Detach();
                subscriptions.Clear();
            }
        }
    }

    private void OnSessionsChanged(SessionManager _, SessionsChangedEventArgs __) => Post("Session list changed");

    private void OnCurrentSessionChanged(SessionManager _, CurrentSessionChangedEventArgs __) =>
        Post("Windows controls target changed");

    private async Task CaptureAsync(SessionManager manager, CancellationToken cancellation)
    {
        var sessions = manager.GetSessions().ToHashSet();
        foreach (var dead in subscriptions.Where(pair => !sessions.Contains(pair.Key)).ToArray())
        {
            dead.Value.Detach();
            subscriptions.Remove(dead.Key);
        }

        var current = manager.GetCurrentSession();
        var reads = new List<Task<SessionView>>(sessions.Count);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(CaptureTimeout);
        foreach (var session in sessions)
        {
            if (!subscriptions.TryGetValue(session, out var subscription))
            {
                var source = session.SourceAppUserModelId;
                var sourceId = subscriptions.Values.FirstOrDefault(entry => entry.Source == source)?.AppId
                    ?? ++nextAppId;
                subscription = new Subscription(this, session, ++nextSessionId, sourceId, source);
                subscription.Attach();
                subscriptions.Add(session, subscription);
            }

            reads.Add(subscription.ReadAsync(Equals(session, current), deadline.Token));
        }

        var rows = await Task.WhenAll(reads).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        Array.Sort(rows, (first, second) => first.Id.CompareTo(second.Id));

        foreach (var row in rows)
        {
            var old = Array.Find(previousRows, item => item.Id == row.Id);
            if (old is null || old.Summary != row.Summary)
                Record(clock.Elapsed, row.Summary);
        }

        foreach (var old in previousRows)
        {
            if (!subscriptions.Values.Any(subscription => subscription.Id == old.Id))
                Record(clock.Elapsed, $"S{old.Id} removed");
        }

        previousRows = rows;
        Publish("Connected to Windows media controls", rows);
    }

    private void Record(TimeSpan at, string message)
    {
        if (history.Count == HistoryLimit)
            history.Dequeue();
        history.Enqueue($"{at:mm\\:ss\\.fff}  {message}");
    }

    private void Publish(string status, SessionView[] rows)
    {
        if (Volatile.Read(ref disposed) == 0)
            Volatile.Write(ref view, new MonitorView(status, rows, history.Reverse().ToArray()));
    }

    private static string DescribeError(Exception error) => $"{error.GetType().Name}, 0x{error.HResult:X8}";

    private readonly record struct Signal(TimeSpan At, string Reason, int SessionId);

    private sealed class Subscription(MediaMonitor owner, Session session, int id, int appId, string source)
    {
        private readonly string appHint = AppHint(source);
        private readonly RedactedField title = new();
        private readonly RedactedField artist = new();
        private readonly RedactedField album = new();

        public int Id => id;
        public int AppId => appId;
        public string Source => source;

        public void Attach()
        {
            try
            {
                session.PlaybackInfoChanged += OnPlaybackChanged;
                session.MediaPropertiesChanged += OnMetadataChanged;
                session.TimelinePropertiesChanged += OnTimelineChanged;
            }
            catch
            {
                Detach();
                throw;
            }
        }

        public void Detach()
        {
            try
            {
                session.PlaybackInfoChanged -= OnPlaybackChanged;
            }
            catch (Exception)
            {
                // A disconnected Windows session may reject event removal.
            }

            try
            {
                session.MediaPropertiesChanged -= OnMetadataChanged;
            }
            catch (Exception)
            {
                // Attempt both removals independently.
            }

            try
            {
                session.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            catch (Exception)
            {
                // A disconnected Windows session may reject event removal.
            }
        }

        public async Task<SessionView> ReadAsync(bool current, CancellationToken cancellation)
        {
            var playback = "Unavailable";
            var reportedType = "Unavailable";
            var timeline = "Timeline unavailable";
            var position = "";
            try
            {
                var info = session.GetPlaybackInfo();
                playback = info.PlaybackStatus.ToString();
                reportedType = info.PlaybackType?.ToString() ?? "Unspecified";
                var time = session.GetTimelineProperties();
                if (time.EndTime > time.StartTime)
                {
                    timeline = "Timeline available";
                    var elapsed = time.Position - time.StartTime;
                    var duration = time.EndTime - time.StartTime;
                    if (elapsed >= TimeSpan.Zero && elapsed <= duration)
                        position = $" · sampled {elapsed:hh\\:mm\\:ss} / {duration:hh\\:mm\\:ss}";
                }

                var metadata = await session.TryGetMediaPropertiesAsync().AsTask(cancellation).ConfigureAwait(false);
                if (metadata is null)
                    return Create("No metadata");

                return Create(
                    $"Title {title.Observe(metadata.Title)} · Artist {artist.Observe(metadata.Artist)} · Album {album.Observe(metadata.AlbumTitle)}",
                    SiteHint(metadata.Artist, metadata.Title, metadata.AlbumTitle));
            }
            catch (OperationCanceledException)
            {
                return Create("Metadata read timed out");
            }
            catch (Exception ex)
            {
                return Create($"Read failed ({DescribeError(ex)})");
            }

            SessionView Create(string fields, string hint = "None") =>
                new(id, appId, appHint, current, playback, reportedType, timeline, position, fields, hint);
        }

        private void OnPlaybackChanged(Session _, PlaybackInfoChangedEventArgs __) => owner.Post("Playback event", id);

        private void OnMetadataChanged(Session _, MediaPropertiesChangedEventArgs __) => owner.Post("Metadata event", id);

        private void OnTimelineChanged(Session _, TimelinePropertiesChangedEventArgs __) => owner.Post("Timeline event", id);
    }
}

internal sealed record MonitorView(string Status, SessionView[] Sessions, string[] History);

internal sealed record SessionView(int Id, int AppId, string App, bool Current, string Playback, string ReportedType,
    string Timeline, string Position, string Fields, string SiteHint)
{
    public string Summary { get; } =
        $"S{Id} · App {AppId} ({App}){(Current ? " · Windows target" : "")} · {Playback} · " +
        $"Type {ReportedType} · {Timeline} · {Fields} · Site hint {SiteHint}";
}
