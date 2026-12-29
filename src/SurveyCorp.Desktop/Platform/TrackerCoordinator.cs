using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Health;
using SurveyCorp.Core.Memory;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Privacy;
using SurveyCorp.Core.Reflection;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Orchestrates Phase 1–5B tracking:
/// - Authoritative foreground elapsed time + Phase 5A effective permission gating
/// - Bidirectional v2 browser bridge with real correlated desktop acks &amp; browser-scoped clears
/// - Opt-in YouTube player events ONLY (zero audible-to-silent completion inference!)
/// - Capture-epoch &amp; foreground-bound async classification/OCR (denied browser contexts block fallback)
/// - Bounded half-open UTC observation lifetimes (fixes the 1-second observation bug)
/// - Content-free Tracking Health aggregator, reconciled Today/Health accounting &amp; isolated self-test
/// </summary>
public sealed class TrackerCoordinator : IDisposable
{
    private readonly JsonSettingsStore _settingsStore;
    private readonly SqliteActivityStore _activityStore;
    private readonly ForegroundTracker _foregroundTracker;
    private readonly SystemEventsMonitor _systemEvents;
    private readonly BrowserBridgeServer _browserBridge;
    private readonly WindowOcrService _ocrService;
    private readonly WindowsResourceProbe _resourceProbe;
    private readonly ContextClassifier _classifier;
    private readonly DecisionRouter _decisionRouter;
    private readonly MemoryAndCorrectionService _memory;
    private readonly ReflectionEngine _reflection;
    private readonly TrackingHealthTracker _health;
    private readonly DispatcherTimer _maintenanceTimer;

    private ActivitySessionEngine? _engine;
    private AppSettings _settings;
    private DateTimeOffset _lastCheckpointUtc;
    private DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private CancellationTokenSource? _contextCts;
    private long _contextSeq;
    private long _permEpoch;
    private bool _lastBrowserPlaying;
    private string? _activeBrowserSource;
    private string? _lastMediaGen;
    private bool _lastMediaEndedForGen;
    private string? _lastCategory;
    private DateTimeOffset? _plannedBreakUntilUtc;
    private string _plannedBreakLabel = "Break";
    private DateTimeOffset? _pausedUntilUtc;
    private DateTimeOffset? _continuousFocusStartUtc;
    private DateTimeOffset? _offGoalStartUtc;
    private DateTimeOffset _lastVerifiedActivityUtc = DateTimeOffset.UtcNow;
    private uint _lastObservedInputTick;
    private long _openObsId;
    private DateTimeOffset _openObsStartUtc;
    private ContextSource _openObsSource;
    private readonly object _dedupLock = new();
    private readonly Queue<string> _seenEventIds = new();
    private readonly HashSet<string> _seenEventIdSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastSeqBySession = new(StringComparer.Ordinal);
    private DateTimeOffset _lastTitleRefreshUtc = DateTimeOffset.MinValue;
    private int _inFlightDepth;
    private bool _trackingActive;
    private bool _disposed;

    public event Action<string, bool>? StatusChanged;
    public event Action<int>? InboxCountChanged;

    public TrackerCoordinator()
    {
        var dataDir = DataPaths.GetDataDirectory();
        Directory.CreateDirectory(dataDir);

        _settingsStore = new JsonSettingsStore(DataPaths.GetSettingsPath());
        _activityStore = new SqliteActivityStore(DataPaths.GetDatabasePath());
        _foregroundTracker = new ForegroundTracker();
        _systemEvents = new SystemEventsMonitor();
        _health = new TrackingHealthTracker();
        _browserBridge = new BrowserBridgeServer(handler: HandleBridgeMessage);
        _ocrService = new WindowOcrService();
        _resourceProbe = new WindowsResourceProbe();
        _classifier = new ContextClassifier();
        _decisionRouter = new DecisionRouter();
        _memory = new MemoryAndCorrectionService(_activityStore);
        _reflection = new ReflectionEngine(_activityStore);

        _settings = _settingsStore.Load();

        _maintenanceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.IdlePollIntervalSeconds, 2, 30))
        };
        _maintenanceTimer.Tick += OnMaintenanceTick;

        _foregroundTracker.ForegroundAppChanged += OnForegroundAppChanged;
        _systemEvents.SessionLocked += OnSessionLocked;
        _systemEvents.SessionUnlocked += OnSessionUnlocked;
        _systemEvents.SystemSuspended += OnSystemSuspended;
        _systemEvents.SystemResumed += OnSystemResumed;
        _browserBridge.BridgeDiagnostic += (reason, isErr) =>
            _health.RecordSourceSignal("bridge", false, reason, DateTimeOffset.UtcNow, isErr);
    }

    public AppSettings Settings => _settings;
    public SqliteActivityStore Store => _activityStore;
    public MemoryAndCorrectionService Memory => _memory;
    public TrackingHealthTracker HealthTracker => _health;
    public bool IsOcrAvailable => _ocrService.IsAvailable;
    public string DataDirectory => DataPaths.GetDataDirectory();
    public string DatabasePath => _activityStore.DatabasePath;
    public bool IsTrackingInitialized => _trackingActive;
    public int PendingInboxCount => _activityStore.GetInboxItems(includeClosed: false).Count;
    public bool IsInPlannedBreak => _plannedBreakUntilUtc.HasValue && DateTimeOffset.UtcNow < _plannedBreakUntilUtc.Value;
    public DateTimeOffset? PlannedBreakUntilUtc => _plannedBreakUntilUtc;
    public string PlannedBreakLabel => _plannedBreakLabel;
    public int PlannedBreakRemainingSeconds =>
        IsInPlannedBreak ? Math.Max(0, (int)Math.Ceiling((_plannedBreakUntilUtc!.Value - DateTimeOffset.UtcNow).TotalSeconds)) : 0;

    public string? CurrentLiveAppName =>
        (_engine is not null && !_engine.IsPaused && !_engine.IsLocked && !_engine.IsSleeping && !_engine.IsIdle && _engine.CurrentInterval?.State == ActivityState.Active)
            ? _engine.CurrentInterval.AppName
            : null;

    public double CurrentLiveAppElapsedSeconds =>
        (_engine?.CurrentInterval is { IsClosed: false, State: ActivityState.Active } iv && !_engine.IsPaused && !_engine.IsLocked && !_engine.IsSleeping && !_engine.IsIdle)
            ? Math.Max(0, (DateTimeOffset.UtcNow - iv.StartUtc).TotalSeconds)
            : 0.0;

    public void StartPlannedBreak(int minutes, string? label = null)
    {
        _plannedBreakUntilUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(minutes, 1, 240));
        _plannedBreakLabel = string.IsNullOrWhiteSpace(label) ? "Break" : label.Trim();
        _continuousFocusStartUtc = null;
        RaiseStatusChanged();
    }

    public void EndPlannedBreak()
    {
        _plannedBreakUntilUtc = null;
        RaiseStatusChanged();
    }

    public void StartTimedPause(int minutes)
    {
        if (!_settings.HasConsented || _engine is null) return;
        var mins = Math.Clamp(minutes, 1, 240);
        _pausedUntilUtc = DateTimeOffset.UtcNow.AddMinutes(mins);
        if (!_engine.IsPaused)
        {
            TogglePause();
        }
        else
        {
            RaiseStatusChanged();
        }
    }

    public DateTimeOffset? PausedUntilUtc => _pausedUntilUtc;

    public double CurrentOffGoalMinutes =>
        _offGoalStartUtc.HasValue
            ? Math.Max(0, (DateTimeOffset.UtcNow - _offGoalStartUtc.Value).TotalMinutes)
            : 0.0;

    public void CloseCurrentOpenObservation(DateTimeOffset boundaryUtc)
    {
        var id = Interlocked.Exchange(ref _openObsId, 0);
        if (id <= 0) return;
        try
        {
            var limit = ObservationAccountingService.GetFreshnessLimit(_openObsSource);
            var clampedEnd = limit == TimeSpan.MaxValue || limit <= TimeSpan.Zero
                ? boundaryUtc
                : (boundaryUtc > _openObsStartUtc + limit ? _openObsStartUtc + limit : boundaryUtc);
            if (clampedEnd > _openObsStartUtc)
            {
                _activityStore.CloseObservation(id, clampedEnd);
            }
        }
        catch (Exception ex)
        {
            _health.RecordSourceSignal("storage", false, $"close_obs_err_{ex.GetType().Name}", DateTimeOffset.UtcNow, isError: true);
        }
    }

    public long AddManualCorrection(long intervalId, DateTimeOffset? startUtc, DateTimeOffset? endUtc, ActivityCategory correctedCategory, string? topic, bool remember)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var corr = new IntervalCorrection
        {
            IntervalId = intervalId,
            CreatedUtc = nowUtc,
            Label = correctedCategory.ToString(),
            StartUtc = startUtc,
            EndUtc = endUtc,
            CorrectedCategory = correctedCategory,
            CorrectedTopic = string.IsNullOrWhiteSpace(topic) ? null : topic.Trim(),
            RememberPreference = remember
        };
        var id = _activityStore.InsertCorrectionReturningId(corr);
        _health.RecordSourceSignal("report", true, "correction_saved", nowUtc);
        RaiseStatusChanged();
        return id;
    }

    public void UndoCorrection(long correctionId)
    {
        _activityStore.UndoCorrection(correctionId, DateTimeOffset.UtcNow);
        _health.RecordSourceSignal("report", true, "correction_undone", DateTimeOffset.UtcNow);
        RaiseStatusChanged();
    }

    public (double Eligible, double Classified, double Unknown, double Passive, double Learning, double Building, double Research, double Communication, double Entertainment, double Other, double? Coverage)
        BuildRangeAccounting(DateOnly endDate, int days)
    {
        var tz = TimeZoneInfo.Local;
        var nowUtc = DateTimeOffset.UtcNow;
        double elig = 0, cls = 0, unk = 0, pas = 0, lrn = 0, bld = 0, res = 0, com = 0, ent = 0, oth = 0;
        for (var i = days - 1; i >= 0; i--)
        {
            var d = endDate.AddDays(-i);
            var (ds, de, _, _) = DayReportBuilder.GetLocalDayBounds(d, tz);
            var ivs = _activityStore.GetIntervalsOverlapping(ds, de);
            var obs = _activityStore.GetObservationsOverlapping(ds, de);
            var cor = _activityStore.GetActiveCorrectionsOverlapping(ds, de);
            var acc = ObservationAccountingService.ReconcileDay(d, tz, ivs, obs, cor, nowUtc);
            elig += acc.EligibleSeconds;
            cls += acc.ClassifiedSeconds;
            unk += acc.UnknownSeconds;
            pas += acc.PassiveMediaSeconds;
            lrn += acc.LearningSeconds;
            bld += acc.BuildingSeconds;
            res += acc.ResearchSeconds;
            com += acc.CommunicationSeconds;
            ent += acc.EntertainmentSeconds;
            oth += acc.OtherSeconds;
        }
        double? cov = elig > 0 ? Math.Clamp(cls / elig, 0.0, 1.0) : null;
        return (elig, cls, unk, pas, lrn, bld, res, com, ent, oth, cov);
    }

    public int CurrentContinuousWorkMinutes =>
        _continuousFocusStartUtc.HasValue
            ? (int)Math.Max(0, (DateTimeOffset.UtcNow - _continuousFocusStartUtc.Value).TotalMinutes)
            : 0;

    public string CurrentStatusLabel
    {
        get
        {
            if (!_settings.HasConsented) return "Waiting for opt-in";
            var baseStatus = _engine?.CurrentStatusLabel ?? (_settings.IsPaused ? "Paused" : "Active");
            var flags = new List<string>();
            if (_settings.EnableRichAppContext) flags.Add("Context");
            if (_settings.EnableBrowserContext) flags.Add("Browser");
            if (_settings.EnableYouTubeMediaEvents) flags.Add("Media");
            if (_settings.EnableScreenOcr) flags.Add("OCR");
            return flags.Count == 0 ? baseStatus : $"{baseStatus} ({string.Join("+", flags)})";
        }
    }

    public void InitializeStorage()
    {
        try
        {
            _activityStore.Initialize();
            _health.RecordSourceSignal("storage", true, "initialized", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _health.RecordSourceSignal("storage", false, $"init_failed_{ex.GetType().Name}", DateTimeOffset.UtcNow, isError: true);
            throw;
        }
    }

    public void StartTracking()
    {
        if (_trackingActive || !_settings.HasConsented)
        {
            return;
        }

        _activityStore.Initialize();
        _engine = new ActivitySessionEngine(
            _activityStore,
            app => _settings.IsAppExcluded(app),
            initialPaused: _settings.IsPaused);

        _engine.RecoverOpenIntervals();

        var nowUtc = DateTimeOffset.UtcNow;
        _sessionStartUtc = nowUtc;
        _lastVerifiedActivityUtc = nowUtc;
        var currentApp = _settings.IsPaused ? null : _foregroundTracker.GetCurrentForegroundAppName();
        _engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, nowUtc, currentApp, "startup"));
        _lastCheckpointUtc = nowUtc;
        _health.RecordSourceSignal("foreground", true, "started", nowUtc);
        _health.RecordSourceSignal("storage", true, "ready", nowUtc);

        _foregroundTracker.Start();
        _systemEvents.Start();
        if (_settings.EnableBrowserContext)
        {
            _browserBridge.Start();
        }

        _maintenanceTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.IdlePollIntervalSeconds, 2, 30));
        _maintenanceTimer.Start();

        _trackingActive = true;
        RaiseStatusChanged();
        InboxCountChanged?.Invoke(PendingInboxCount);
    }

    public void AcceptConsentAndStart(bool startWithWindows)
    {
        Interlocked.Increment(ref _permEpoch);
        _settings = _settings with
        {
            HasConsented = true,
            ConsentedAtUtc = DateTimeOffset.UtcNow,
            StartWithWindows = startWithWindows
        };
        _settingsStore.Save(_settings);
        StartupManager.SetEnabled(startWithWindows);
        StartTracking();
    }

    public void TogglePause()
    {
        if (!_settings.HasConsented || _engine is null)
        {
            return;
        }

        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        var nowUtc = DateTimeOffset.UtcNow;
        if (_engine.IsPaused)
        {
            _settings = _settings with { IsPaused = false };
            _settingsStore.Save(_settings);
            _lastVerifiedActivityUtc = nowUtc;
            var app = _foregroundTracker.GetCurrentForegroundAppName();
            _engine.Apply(new TimelineEvent(TimelineEventKind.Resumed, nowUtc, app, "user-resume"));
        }
        else
        {
            _settings = _settings with { IsPaused = true };
            _settingsStore.Save(_settings);
            CloseCurrentOpenObservation(nowUtc);
            _offGoalStartUtc = null;
            _engine.Apply(new TimelineEvent(TimelineEventKind.Paused, nowUtc, null, "user-pause"));
            _lastBrowserPlaying = false;
            _activeBrowserSource = null;
        }

        _lastCheckpointUtc = nowUtc;
        RaiseStatusChanged();
    }

    public void UpdateSettings(AppSettings updated)
    {
        Interlocked.Increment(ref _permEpoch);

        var normalizedExclusions = updated.ExcludedApps
            .Select(AppNameNormalizer.Normalize)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sanitized = updated with
        {
            IdleThresholdSeconds = Math.Clamp(updated.IdleThresholdSeconds, 30, 3600),
            CheckpointIntervalSeconds = Math.Clamp(updated.CheckpointIntervalSeconds, 5, 300),
            IdlePollIntervalSeconds = Math.Clamp(updated.IdlePollIntervalSeconds, 1, 60),
            OcrMinIntervalSeconds = Math.Clamp(updated.OcrMinIntervalSeconds, 5, 300),
            DailyReminderCap = Math.Clamp(updated.DailyReminderCap, 0, 20),
            ExcludedApps = normalizedExclusions,
            ApprovedBrowserSites = updated.ApprovedBrowserSites
                .Select(s => s.Trim().ToLowerInvariant().Replace("www.", ""))
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AllowedOcrApps = updated.AllowedOcrApps
                .Select(AppNameNormalizer.Normalize)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        var startupChanged = sanitized.StartWithWindows != _settings.StartWithWindows;
        var browserChanged = sanitized.EnableBrowserContext != _settings.EnableBrowserContext;
        _settings = sanitized;
        _settingsStore.Save(_settings);

        if (startupChanged)
        {
            StartupManager.SetEnabled(_settings.StartWithWindows);
        }

        if (browserChanged && _settings.EnableBrowserContext && _trackingActive)
        {
            _browserBridge.Start();
        }
        else if (!_settings.EnableBrowserContext)
        {
            CancelInFlightContext();
            _browserBridge.Stop();
            _activeBrowserSource = null;
            _lastBrowserPlaying = false;
        }

        _maintenanceTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.IdlePollIntervalSeconds, 2, 30));

        if (_engine is not null)
        {
            _engine.UpdateExclusionPredicate(app => _settings.IsAppExcluded(app), DateTimeOffset.UtcNow);
            RaiseStatusChanged();
        }
    }

    public TodayReport BuildTodayReport(DateOnly? localDate = null)
    {
        var tz = TimeZoneInfo.Local;
        var nowUtc = DateTimeOffset.UtcNow;
        var todayLocal = localDate ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime);
        var (dayStartUtc, dayEndUtc, _, _) = DayReportBuilder.GetLocalDayBounds(todayLocal, tz);

        var intervals = _activityStore.GetIntervalsOverlapping(dayStartUtc, dayEndUtc);
        var report = DayReportBuilder.Build(todayLocal, intervals, nowUtc, tz, CurrentStatusLabel);
        _health.RecordStage("reconciled");
        return report;
    }

    public ReconciledDayAccounting BuildReconciledAccounting(DateOnly? localDate = null)
    {
        var tz = TimeZoneInfo.Local;
        var nowUtc = DateTimeOffset.UtcNow;
        var todayLocal = localDate ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime);
        var (dayStartUtc, dayEndUtc, _, _) = DayReportBuilder.GetLocalDayBounds(todayLocal, tz);

        var intervals = _activityStore.GetIntervalsOverlapping(dayStartUtc, dayEndUtc);
        var observations = _activityStore.GetObservationsOverlapping(dayStartUtc, dayEndUtc);
        var corrections = _activityStore.GetActiveCorrectionsOverlapping(dayStartUtc, dayEndUtc);
        return ObservationAccountingService.ReconcileDay(todayLocal, tz, intervals, observations, corrections, nowUtc);
    }

    public TrackingHealthSnapshot BuildHealthSnapshot(string scope = "today")
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var tz = TimeZoneInfo.Local;
        var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime);
        var acc = BuildReconciledAccounting(todayLocal);

        var overallState = !_settings.HasConsented ? HealthSourceState.Blocked
            : (_settings.IsPaused || _engine?.IsPaused == true) ? HealthSourceState.Paused
            : (_engine?.IsLocked == true || _engine?.IsSleeping == true) ? HealthSourceState.Paused
            : HealthSourceState.Active;

        var overallReason = !_settings.HasConsented ? "awaiting_consent"
            : (_settings.IsPaused || _engine?.IsPaused == true) ? "user_paused"
            : (_engine?.IsLocked == true) ? "session_locked"
            : (_engine?.IsSleeping == true) ? "system_sleeping"
            : "tracking_active";

        var sources = new List<SourceHealthRow>
        {
            BuildSourceRow("foreground", "Foreground App", _settings.HasConsented ? "Granted" : "Off", _trackingActive ? "Active" : "Disconnected", _settings.HasConsented, null, "Start tracking", nowUtc),
            BuildSourceRow("idle", "Input Idle", _settings.HasConsented ? "Granted" : "Off", _trackingActive ? "Active" : "Disconnected", _settings.HasConsented, 30, "Check maintenance timer", nowUtc),
            BuildSourceRow("system", "Lock / Sleep", "Granted", _trackingActive ? "Active" : "Disconnected", _settings.HasConsented, null, "OS events listener", nowUtc),
            BuildSourceRow("title", "Window Title (Optional)", _settings.EnableRichAppContext ? "Opt-in On" : "Off", _settings.EnableRichAppContext ? "Local" : "Disabled", _settings.EnableRichAppContext, 120, "Enable Rich App Context in Settings", nowUtc),
            BuildSourceRow("chrome", "Chrome Extension", _settings.EnableBrowserContext ? "Opt-in On" : "Off", _settings.EnableBrowserContext ? "Bridge v2" : "Disabled", _settings.EnableBrowserContext, 120, "Install/enable extension in Chrome", nowUtc),
            BuildSourceRow("edge", "Edge Extension", _settings.EnableBrowserContext ? "Opt-in On" : "Off", _settings.EnableBrowserContext ? "Bridge v2" : "Disabled", _settings.EnableBrowserContext, 120, "Install/enable extension in Edge", nowUtc),
            BuildSourceRow("bridge", "Native Bridge (Pipe v2)", _settings.EnableBrowserContext ? "Opt-in On" : "Off", _settings.EnableBrowserContext ? "Listening" : "Stopped", _settings.EnableBrowserContext, 120, "Check com.surveycorp.bridge host", nowUtc),
            BuildSourceRow("youtube", "YouTube Player Events", _settings.EnableYouTubeMediaEvents ? "Opt-in On" : "Off", _settings.EnableYouTubeMediaEvents ? "Awaiting Player" : "Disabled", _settings.EnableYouTubeMediaEvents, 120, "Enable optional player events", nowUtc),
            BuildSourceRow("ocr", "Offline OCR", _settings.EnableScreenOcr ? (_ocrService.IsAvailable ? "Opt-in On" : "Unavailable") : "Off", _ocrService.IsAvailable ? "Local" : "Unsupported", _settings.EnableScreenOcr && _ocrService.IsAvailable, 60, "Allow specific apps in Settings", nowUtc),
            BuildSourceRow("classifier", "Context Classifier", "Granted", "Local Deterministic", _settings.HasConsented, null, "Check Tracking Health pipeline", nowUtc),
            BuildSourceRow("storage", "SQLite Storage", "Granted", "Local WAL", true, null, "Check disk space and permissions", nowUtc),
            BuildSourceRow("decision", "Decision Router", "Granted", "Local Policy", _settings.HasConsented, null, "No action required", nowUtc),
            BuildSourceRow("inbox", "Inbox Delivery", "Granted", "Local DB", _settings.HasConsented, null, "Quiet inbox is normal", nowUtc),
            BuildSourceRow("report", "Report Aggregation", "Granted", "Reconciled UTC", _settings.HasConsented, null, "No action required", nowUtc),
        };

        var staleCount = sources.Count(s => s.State == HealthSourceState.Stale);
        var (lastVerified, unresolvedErr, recentReasons) = _health.GetSummaryMeta();
        if (unresolvedErr > 0 && overallState == HealthSourceState.Active)
        {
            overallState = HealthSourceState.Error;
            overallReason = "unresolved_errors";
        }
        else if (staleCount > 0 && overallState == HealthSourceState.Active)
        {
            overallState = HealthSourceState.Stale;
            overallReason = "stale_sources_detected";
        }

        return new TrackingHealthSnapshot(
            CapturedUtc: nowUtc,
            Scope: scope,
            OverallState: overallState,
            OverallReason: overallReason,
            LastVerifiedEndToEndUtc: lastVerified,
            EligibleSeconds: acc.EligibleSeconds,
            ClassifiedSeconds: acc.ClassifiedSeconds,
            UnknownSeconds: acc.UnknownSeconds,
            PassiveMediaSeconds: acc.PassiveMediaSeconds,
            CoverageRatio: acc.CoverageRatio,
            StaleSourceCount: staleCount,
            UnresolvedErrorCount: unresolvedErr,
            Sources: sources,
            Pipeline: _health.GetPipelineCounters(),
            RecentReasons: recentReasons);
    }

    private SourceHealthRow BuildSourceRow(
        string id,
        string name,
        string perm,
        string conn,
        bool enabled,
        int? freshnessSec,
        string remedy,
        DateTimeOffset nowUtc)
    {
        var snap = _health.GetSourceSnapshot(id);
        HealthSourceState state;
        if (snap.HasError)
        {
            state = HealthSourceState.Error;
        }
        else if (!enabled)
        {
            state = perm == "Unavailable" ? HealthSourceState.Unsupported : HealthSourceState.Off;
        }
        else if (!_settings.HasConsented)
        {
            state = HealthSourceState.Blocked;
        }
        else if (_settings.IsPaused || _engine?.IsPaused == true || _engine?.IsLocked == true || _engine?.IsSleeping == true)
        {
            state = HealthSourceState.Paused;
        }
        else if (!snap.Seen)
        {
            state = HealthSourceState.Waiting;
        }
        else if (freshnessSec.HasValue && snap.LastAcceptedUtc.HasValue && (nowUtc - snap.LastAcceptedUtc.Value).TotalSeconds > freshnessSec.Value)
        {
            state = HealthSourceState.Stale;
        }
        else if (snap.LastAcceptedUtc.HasValue)
        {
            state = HealthSourceState.Active;
        }
        else
        {
            state = HealthSourceState.Waiting;
        }

        return new SourceHealthRow(
            SourceId: id,
            DisplayName: name,
            Permission: perm,
            Connection: conn,
            State: state,
            LastSignalUtc: snap.LastSignalUtc,
            LastAcceptedUtc: snap.LastAcceptedUtc,
            FreshnessLimitSeconds: freshnessSec,
            AcceptedCount: snap.Accepted,
            RejectedCount: snap.Rejected,
            LastReason: snap.LastReason,
            Remedy: state is HealthSourceState.Active or HealthSourceState.Off ? string.Empty : remedy);
    }

    public SelfTestReport RunLocalSelfTest()
    {
        return LocalSelfTestRunner.Run(_settings, _health, _ocrService.IsAvailable);
    }

    public void ResetDiagnostics()
    {
        _health.ResetDiagnostics();
    }

    public BrowserBridgeAck HandleBridgeMessage(BrowserContextMessage msg)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var browserId = msg.Browser is "chrome" or "edge" ? msg.Browser : "bridge";
        _health.RecordStage("received");

        if (string.Equals(msg.Type, "clear", StringComparison.OrdinalIgnoreCase))
        {
            // Browser-scoped clear: stale Chrome clear must NEVER wipe newer Edge context!
            if (_activeBrowserSource is null ||
                msg.Browser is null ||
                string.Equals(_activeBrowserSource, msg.Browser, StringComparison.OrdinalIgnoreCase))
            {
                _lastBrowserPlaying = false;
                _activeBrowserSource = null;
                _lastMediaGen = null;
                _lastMediaEndedForGen = false;
                CancelInFlightContext();
                _health.RecordSourceSignal(browserId, true, "cleared", nowUtc);
                _health.RecordSourceSignal("bridge", true, "cleared", nowUtc);
                return new BrowserBridgeAck(true, true, msg.EventId, "desktop_clear", "cleared");
            }

            _health.RecordStage("filtered");
            _health.RecordSourceSignal(browserId, false, "stale_cross_browser_clear_ignored", nowUtc);
            return new BrowserBridgeAck(true, false, msg.EventId, "desktop_clear", "ignored_other_browser");
        }

        if (_engine is null)
        {
            _health.RecordStage("dropped");
            _health.RecordSourceSignal("bridge", false, "engine_not_ready", nowUtc);
            return new BrowserBridgeAck(false, false, msg.EventId, "desktop_validation", "engine_not_ready");
        }

        var currentApp = _engine.CurrentInterval?.AppName;
        var isMediaMsg = string.Equals(msg.Type, "media", StringComparison.OrdinalIgnoreCase);

        var perm = isMediaMsg
            ? EffectivePermissionEvaluator.EvaluateMediaEvent(_settings, _engine.IsPaused, _engine.IsLocked, _engine.IsSleeping, currentApp, msg.Approved, msg.IsPrivate, msg.Host)
            : EffectivePermissionEvaluator.EvaluateBrowserMessage(_settings, _engine.IsPaused, _engine.IsLocked, _engine.IsSleeping, currentApp, msg.Approved, msg.IsPrivate, msg.Host);

        if (!perm.Allowed)
        {
            _health.RecordStage("filtered");
            _health.RecordSourceSignal(browserId, false, perm.ReasonCode, nowUtc);
            _health.RecordSourceSignal("bridge", false, perm.ReasonCode, nowUtc);
            if (isMediaMsg) _health.RecordSourceSignal("youtube", false, perm.ReasonCode, nowUtc);
            return new BrowserBridgeAck(true, false, msg.EventId, "desktop_permission", perm.ReasonCode);
        }

        // D-02: Sender browser must match active foreground app (prevents Chrome/Edge cross-talk).
        if (!string.IsNullOrWhiteSpace(msg.Browser) && !string.IsNullOrWhiteSpace(currentApp))
        {
            var fgLower = currentApp.ToLowerInvariant();
            var matches = (msg.Browser == "chrome" && fgLower.Contains("chrome"))
                || (msg.Browser == "edge" && (fgLower.Contains("edge") || fgLower.Contains("msedge")));
            if (!matches && EffectivePermissionEvaluator.IsBrowserApp(currentApp))
            {
                _health.RecordStage("filtered");
                _health.RecordSourceSignal(browserId, false, "browser_foreground_mismatch", nowUtc);
                return new BrowserBridgeAck(true, false, msg.EventId, "desktop_validation", "browser_foreground_mismatch");
            }
        }

        // D-02: Bounded LRU dedup for eventId retries + monotonic seq check per sessionId.
        lock (_dedupLock)
        {
            if (!string.IsNullOrEmpty(msg.EventId))
            {
                if (_seenEventIdSet.Contains(msg.EventId))
                {
                    _health.RecordStage("deduplicated");
                    _health.RecordSourceSignal(browserId, false, "duplicate_event_id", nowUtc);
                    return new BrowserBridgeAck(true, false, msg.EventId, "desktop_validation", "duplicate_event_id");
                }
                _seenEventIdSet.Add(msg.EventId);
                _seenEventIds.Enqueue(msg.EventId);
                while (_seenEventIds.Count > 256)
                {
                    var old = _seenEventIds.Dequeue();
                    _seenEventIdSet.Remove(old);
                }
            }

            if (!string.IsNullOrEmpty(msg.SessionId) && msg.Seq > 0)
            {
                if (_lastSeqBySession.TryGetValue(msg.SessionId, out var prevSeq) && msg.Seq <= prevSeq)
                {
                    _health.RecordStage("filtered");
                    _health.RecordSourceSignal(browserId, false, "out_of_order_seq", nowUtc);
                    return new BrowserBridgeAck(true, false, msg.EventId, "desktop_validation", "out_of_order_seq");
                }
                _lastSeqBySession[msg.SessionId] = msg.Seq;
            }
        }

        // Strict player-event completion check: ONLY explicit 'ended' bound to opaque mediaGen counts as mediaJustEnded!
        // Pause, mute, seek, focus loss, ad, or source replacement NEVER infer completion!
        var mediaJustEnded = false;
        var isPassivePlaying = false;
        if (isMediaMsg)
        {
            var mState = msg.MediaState ?? "unknown";
            if (mState == "replaced")
            {
                _lastMediaGen = msg.MediaGen;
                _lastMediaEndedForGen = false;
                _lastBrowserPlaying = false;
            }
            else if (mState == "playing")
            {
                if (!string.IsNullOrEmpty(msg.MediaGen) && msg.MediaGen != _lastMediaGen)
                {
                    _lastMediaGen = msg.MediaGen;
                    _lastMediaEndedForGen = false;
                }
                _lastBrowserPlaying = true;
                isPassivePlaying = true;
            }
            else if (mState == "ended")
            {
                var genMatches = !string.IsNullOrEmpty(msg.MediaGen) && msg.MediaGen == _lastMediaGen;
                if (!_lastMediaEndedForGen && (genMatches || string.IsNullOrEmpty(_lastMediaGen)))
                {
                    mediaJustEnded = true;
                    _lastMediaEndedForGen = true;
                    _lastMediaGen = msg.MediaGen;
                }
                _lastBrowserPlaying = false;
            }
            else
            {
                // paused / muted / seeking / buffering / hidden / unknown -> NEVER imply completion
                _lastBrowserPlaying = false;
            }

            _health.RecordSourceSignal("youtube", true, mState, nowUtc);
        }

        _activeBrowserSource = msg.Browser ?? _activeBrowserSource;
        _health.RecordStage("validated");
        _health.RecordSourceSignal(browserId, true, msg.IsPeriodicRefresh ? "periodic_refresh" : "accepted", nowUtc);
        _health.RecordSourceSignal("bridge", true, "accepted", nowUtc);

        ScheduleContextClassification(
            currentApp,
            ContextSource.BrowserExtension,
            msg.Title,
            isPassivePlaying,
            isApprovedSite: true,
            isPrivate: false,
            mediaJustEnded: mediaJustEnded,
            expectedBrowserSource: msg.Browser);

        return new BrowserBridgeAck(true, true, msg.EventId, "desktop_commit", "accepted");
    }

    public void RespondToInboxItem(long itemId, string responseKind)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var item = _activityStore.GetInboxItems(includeClosed: true).FirstOrDefault(x => x.Id == itemId);
        if (item is null)
        {
            return;
        }

        var state = string.Equals(responseKind, "dismiss", StringComparison.OrdinalIgnoreCase)
            ? InboxItemState.Dismissed
            : InboxItemState.Answered;

        _activityStore.UpdateInboxItemState(itemId, state, nowUtc, responseKind);
        _activityStore.RecordReminderEvent(itemId, responseKind, item.Tone, nowUtc);

        var currentAdapt = _activityStore.GetAdaptationState();
        var updatedAdapt = AdaptiveReminderPolicy.ApplyFeedback(currentAdapt, responseKind, nowUtc);
        _activityStore.SaveAdaptationState(updatedAdapt);

        if (item.Kind == InboxItemKind.Reflection &&
            string.Equals(responseKind, "accept", StringComparison.OrdinalIgnoreCase) &&
            item.ProposedTargetMinutes.HasValue)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var activeGoal = _memory.GetActiveDailyGoal(today);
            if (activeGoal is not null)
            {
                _activityStore.UpsertGoal(activeGoal with
                {
                    TargetMinutes = item.ProposedTargetMinutes.Value,
                    UpdatedUtc = nowUtc
                });
            }
        }

        InboxCountChanged?.Invoke(PendingInboxCount);
    }

    public void ResetAdaptation()
    {
        _activityStore.SaveAdaptationState(AdaptiveReminderPolicy.ResetToDefaults(DateTimeOffset.UtcNow));
    }

    public void DeleteLearnedAssociations()
    {
        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        _activityStore.DeleteLearnedAssociations();
    }

    public void DeleteAllLocalActivityData()
    {
        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        Interlocked.Exchange(ref _openObsId, 0);
        _offGoalStartUtc = null;
        _activeBrowserSource = null;
        _lastBrowserPlaying = false;
        _lastMediaGen = null;
        _lastMediaEndedForGen = false;
        _activityStore.DeleteAllActivityData();
        if (_engine is not null)
        {
            _engine.ResetInMemoryState(_settings.IsPaused);
            if (_settings.HasConsented)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var app = _settings.IsPaused ? null : _foregroundTracker.GetCurrentForegroundAppName();
                _engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, nowUtc, app, "post-delete"));
                _lastCheckpointUtc = nowUtc;
            }
        }

        RaiseStatusChanged();
        InboxCountChanged?.Invoke(0);
    }

    public void Shutdown()
    {
        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        if (!_trackingActive || _engine is null)
        {
            return;
        }

        _maintenanceTimer.Stop();
        _browserBridge.Stop();
        CloseCurrentOpenObservation(DateTimeOffset.UtcNow);
        _engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, DateTimeOffset.UtcNow, null, "quit"));
        _trackingActive = false;
    }

    private void OnForegroundAppChanged(string? appName)
    {
        if (_engine is null)
        {
            return;
        }

        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        var nowUtc = DateTimeOffset.UtcNow;
        _lastVerifiedActivityUtc = nowUtc;
        CloseCurrentOpenObservation(nowUtc);
        _offGoalStartUtc = null;
        _engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, nowUtc, appName, "foreground"));
        _health.RecordSourceSignal("foreground", true, "changed", nowUtc);
        RaiseStatusChanged();

        var perm = EffectivePermissionEvaluator.EvaluateForeground(_settings, _engine.IsPaused, _engine.IsLocked, _engine.IsSleeping, appName);
        if (!perm.Allowed)
        {
            _health.RecordStage("filtered");
            return;
        }

        // Browser windows NEVER fall back to WindowTitle or OCR when extension approval is absent/denied.
        if (EffectivePermissionEvaluator.IsBrowserApp(appName))
        {
            _health.RecordStage("pending");
            return;
        }

        if (perm.AllowTitleFallback || perm.AllowOcrFallback)
        {
            ScheduleContextClassification(appName, ContextSource.WindowTitle, transientTitle: null, isPassiveMedia: false, isApprovedSite: true, isPrivate: false);
        }
    }

    private void ScheduleContextClassification(
        string? appName,
        ContextSource source,
        string? transientTitle,
        bool isPassiveMedia,
        bool isApprovedSite,
        bool isPrivate,
        bool mediaJustEnded = false,
        string? expectedBrowserSource = null)
    {
        var seq = Interlocked.Increment(ref _contextSeq);
        var permEpoch = Interlocked.Read(ref _permEpoch);
        var gen = _activityStore.DataGeneration;
        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _contextCts, cts);
        if (prevCts is not null)
        {
            _health.RecordStage("superseded");
            prevCts.Cancel();
            prevCts.Dispose();
        }

        var sw = Stopwatch.StartNew();
        var depth = Interlocked.Increment(ref _inFlightDepth);
        _health.SetQueueDepth(depth);

        string? text = transientTitle;
        if (text is null && source == ContextSource.WindowTitle && _settings.EnableRichAppContext && !EffectivePermissionEvaluator.IsBrowserApp(appName))
        {
            text = _foregroundTracker.GetTransientForegroundTitle();
            if (!string.IsNullOrWhiteSpace(text))
            {
                _health.RecordSourceSignal("title", true, "captured", DateTimeOffset.UtcNow);
            }
        }

        var intervalId = _engine?.CurrentInterval?.Id;
        var nowUtc = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var activeGoal = _memory.GetActiveDailyGoal(today);
        var ambition = _memory.GetActiveAmbition();

        Task.Run(() =>
        {
            try
            {
                if (IsStale(cts, seq, permEpoch, gen, appName, expectedBrowserSource))
                {
                    _health.RecordStage("superseded");
                    return;
                }

                // Selective offline OCR fallback strictly for NON-browser explicitly allowed apps!
                var effectiveSource = source;
                if (string.IsNullOrWhiteSpace(text) && !EffectivePermissionEvaluator.IsBrowserApp(appName) && _settings.IsOcrAllowedForApp(appName))
                {
                    var hwnd = WindowOcrService.GetActiveWindowHandle();
                    var ocrText = _ocrService.TryExtractTransientTextForActiveWindow(hwnd, _settings.OcrMinIntervalSeconds, cts.Token);
                    if (!string.IsNullOrWhiteSpace(ocrText))
                    {
                        text = ocrText;
                        effectiveSource = ContextSource.Ocr;
                        _health.RecordSourceSignal("ocr", true, "captured", DateTimeOffset.UtcNow);
                    }
                    else
                    {
                        _health.RecordSourceSignal("ocr", false, "no_text_or_rate_limited", DateTimeOffset.UtcNow);
                    }
                }

                if (IsStale(cts, seq, permEpoch, gen, appName, expectedBrowserSource))
                {
                    _health.RecordStage("superseded");
                    return;
                }

                var prefs = _activityStore.GetActivePreferences();
                var cls = _classifier.Classify(new ContextSignalInput(
                    appName,
                    text,
                    effectiveSource,
                    isPassiveMedia,
                    isApprovedSite,
                    isPrivate,
                    activeGoal?.Title,
                    ambition?.Title), prefs);

                // Drop raw transient text immediately after classification.
                text = null;

                _health.RecordStage("classified");
                _health.RecordSourceSignal("classifier", !cls.WasSkippedSensitiveOrDenied, cls.WasSkippedSensitiveOrDenied ? "skipped_denied" : "classified", DateTimeOffset.UtcNow);

                if (cls.Category == ActivityCategory.Unknown)
                {
                    _health.RecordStage("unknown");
                }

                if (cls.WasSkippedSensitiveOrDenied || IsStale(cts, seq, permEpoch, gen, appName, expectedBrowserSource))
                {
                    _health.RecordStage(cls.WasSkippedSensitiveOrDenied ? "filtered" : "superseded");
                    return;
                }

                // D-04: Close previous open observation at this boundary before inserting the new one!
                CloseCurrentOpenObservation(nowUtc);

                // FIX Phase 5B: Write REAL bounded half-open evidence lifetime instead of EndUtc = nowUtc.AddSeconds(1)!
                var freshness = ObservationAccountingService.GetFreshnessLimit(effectiveSource);
                var obsEndUtc = freshness > TimeSpan.Zero ? nowUtc + freshness : nowUtc.AddSeconds(1);

                var obsId = _activityStore.InsertObservation(new ContextObservation
                {
                    IntervalId = intervalId,
                    StartUtc = nowUtc,
                    EndUtc = obsEndUtc,
                    AppName = appName,
                    Source = effectiveSource,
                    Category = cls.Category,
                    CoarseTopic = cls.CoarseTopic,
                    Uncertainty = cls.Uncertainty,
                    IsPassiveMedia = cls.IsPassiveMedia,
                    GoalId = activeGoal?.Id ?? ambition?.Id,
                    EvidenceSummary = cls.EvidenceSummary,
                    CreatedUtc = nowUtc
                }, gen);

                if (obsId <= 0)
                {
                    _health.RecordStage("dropped");
                    _health.RecordSourceSignal("storage", false, "stale_generation_drop", DateTimeOffset.UtcNow);
                    return;
                }

                _openObsStartUtc = nowUtc;
                _openObsSource = effectiveSource;
                Interlocked.Exchange(ref _openObsId, obsId);

                _health.RecordStage("committed", sw.Elapsed.TotalMilliseconds);
                _health.RecordSourceSignal("storage", true, "committed", DateTimeOffset.UtcNow);

                var switchedToBuilding = _lastCategory == ActivityCategory.Learning.ToString() && cls.Category == ActivityCategory.Building;
                _lastCategory = cls.Category.ToString();
                if (cls.Category == ActivityCategory.Building)
                {
                    _continuousFocusStartUtc ??= nowUtc;
                    _offGoalStartUtc = null;
                }
                else if (cls.Category is ActivityCategory.Entertainment or ActivityCategory.Distraction)
                {
                    _continuousFocusStartUtc = null;
                    _offGoalStartUtc ??= nowUtc;
                }
                else
                {
                    _continuousFocusStartUtc = null;
                    if (cls.Category is ActivityCategory.Learning or ActivityCategory.Research)
                    {
                        _offGoalStartUtc = null;
                    }
                }

                var adapt = _activityStore.GetAdaptationState();
                var (dayStart, dayEnd, _, _) = DayReportBuilder.GetLocalDayBounds(today, TimeZoneInfo.Local);
                var deliveredToday = _activityStore.CountDeliveredRemindersBetween(dayStart, dayEnd);
                var lastDelivered = _activityStore.GetLastDeliveredReminderUtc();

                var decision = _decisionRouter.Decide(new DecisionInput(
                    NowUtc: nowUtc,
                    LocalTime: TimeOnly.FromDateTime(DateTime.Now),
                    CurrentCategory: cls.Category,
                    CoarseTopic: cls.CoarseTopic,
                    Uncertainty: cls.Uncertainty,
                    IsPassiveMedia: cls.IsPassiveMedia,
                    MediaJustEnded: mediaJustEnded,
                    SwitchedToBuilding: switchedToBuilding,
                    IsInPlannedBreak: IsInPlannedBreak,
                    IsUserPausedOrLocked: _engine?.IsPaused == true || _engine?.IsLocked == true,
                    ContinuousWorkMinutes: CurrentContinuousWorkMinutes,
                    DeliveredTodayCount: deliveredToday,
                    LastDeliveredUtc: lastDelivered,
                    HasActiveGoal: activeGoal is not null || ambition is not null,
                    EvidenceSummary: cls.EvidenceSummary,
                    OffGoalMinutes: CurrentOffGoalMinutes), _settings, adapt);

                _health.RecordStage("decision");
                _health.RecordSourceSignal("decision", true, decision.Action.ToString(), DateTimeOffset.UtcNow);

                if (decision.Action is DecisionAction.Remind or DecisionAction.Clarify or DecisionAction.SuggestBreak or DecisionAction.Encourage)
                {
                    var kind = decision.Action switch
                    {
                        DecisionAction.Clarify => InboxItemKind.Clarify,
                        DecisionAction.SuggestBreak => InboxItemKind.BreakSuggestion,
                        DecisionAction.Encourage => InboxItemKind.Encourage,
                        _ => mediaJustEnded ? InboxItemKind.FollowUp : InboxItemKind.Remind
                    };

                    var contextKey = $"{kind}:{cls.CoarseTopic}:{today:yyyy-MM-dd}";
                    var inserted = _activityStore.InsertInboxItemIfNotDuplicate(new InboxItem
                    {
                        Kind = kind,
                        State = InboxItemState.Pending,
                        CreatedUtc = nowUtc,
                        EligibleAfterUtc = decision.NextEligibleUtc ?? nowUtc,
                        ExpiresUtc = nowUtc.AddHours(6),
                        ContextKey = contextKey,
                        IntervalId = intervalId,
                        ObservationId = obsId,
                        GoalId = activeGoal?.Id ?? ambition?.Id,
                        Title = decision.Title,
                        Message = decision.Message,
                        EvidenceSummary = decision.EvidenceSummary,
                        Uncertainty = decision.Uncertainty,
                        Tone = decision.Tone
                    }, gen);

                    if (inserted.HasValue)
                    {
                        _health.RecordStage("delivered");
                        _health.RecordSourceSignal("inbox", true, "delivered", DateTimeOffset.UtcNow);
                        InboxCountChanged?.Invoke(PendingInboxCount);
                    }
                    else
                    {
                        _health.RecordStage("deduplicated");
                    }
                }
                else
                {
                    _health.RecordStage("suppressed");
                }
            }
            catch (Exception ex)
            {
                _health.RecordStage("failed");
                _health.RecordSourceSignal("storage", false, $"commit_failed_{ex.GetType().Name}", DateTimeOffset.UtcNow, isError: true);
            }
            finally
            {
                var d = Interlocked.Decrement(ref _inFlightDepth);
                _health.SetQueueDepth(d);
            }
        }, cts.Token);
    }

    private bool IsStale(
        CancellationTokenSource cts,
        long seq,
        long permEpoch,
        long dataGen,
        string? expectedApp,
        string? expectedBrowserSource)
    {
        if (cts.IsCancellationRequested) return true;
        if (seq != Interlocked.Read(ref _contextSeq)) return true;
        if (permEpoch != Interlocked.Read(ref _permEpoch)) return true;
        if (dataGen != _activityStore.DataGeneration) return true;
        if (_engine?.CurrentInterval?.AppName != expectedApp && expectedApp is not null) return true;
        if (expectedBrowserSource is not null && _activeBrowserSource is not null &&
            !string.Equals(expectedBrowserSource, _activeBrowserSource, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private void CancelInFlightContext()
    {
        Interlocked.Increment(ref _contextSeq);
        var prev = Interlocked.Exchange(ref _contextCts, null);
        prev?.Cancel();
        prev?.Dispose();
    }

    private void OnSessionLocked()
    {
        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        CloseCurrentOpenObservation(DateTimeOffset.UtcNow);
        _offGoalStartUtc = null;
        _engine?.Apply(new TimelineEvent(TimelineEventKind.SessionLocked, DateTimeOffset.UtcNow, null, "lock"));
        _health.RecordSourceSignal("system", true, "locked", DateTimeOffset.UtcNow);
        RaiseStatusChanged();
    }

    private void OnSessionUnlocked()
    {
        if (_engine is null) return;
        Interlocked.Increment(ref _permEpoch);
        var app = _foregroundTracker.GetCurrentForegroundAppName();
        _engine.Apply(new TimelineEvent(TimelineEventKind.SessionUnlocked, DateTimeOffset.UtcNow, app, "unlock"));
        _health.RecordSourceSignal("system", true, "unlocked", DateTimeOffset.UtcNow);
        RaiseStatusChanged();
    }

    private void OnSystemSuspended()
    {
        Interlocked.Increment(ref _permEpoch);
        CancelInFlightContext();
        CloseCurrentOpenObservation(DateTimeOffset.UtcNow);
        _offGoalStartUtc = null;
        _engine?.Apply(new TimelineEvent(TimelineEventKind.SystemSuspended, DateTimeOffset.UtcNow, null, "suspend"));
        _health.RecordSourceSignal("system", true, "suspended", DateTimeOffset.UtcNow);
        RaiseStatusChanged();
    }

    private void OnSystemResumed()
    {
        if (_engine is null) return;
        Interlocked.Increment(ref _permEpoch);
        var app = _foregroundTracker.GetCurrentForegroundAppName();
        _engine.Apply(new TimelineEvent(TimelineEventKind.SystemResumed, DateTimeOffset.UtcNow, app, "resume"));
        _health.RecordSourceSignal("system", true, "resumed", DateTimeOffset.UtcNow);
        RaiseStatusChanged();
    }

    private void OnMaintenanceTick(object? sender, EventArgs e)
    {
        if (_engine is null) return;

        var nowUtc = DateTimeOffset.UtcNow;

        // Auto-resume from timed pause when due
        if (_pausedUntilUtc.HasValue && nowUtc >= _pausedUntilUtc.Value && _engine.IsPaused)
        {
            _pausedUntilUtc = null;
            TogglePause();
        }

        // Auto-end planned break when due
        if (_plannedBreakUntilUtc.HasValue && nowUtc >= _plannedBreakUntilUtc.Value)
        {
            EndPlannedBreak();
        }

        var (rawInputTick, idleDuration) = _foregroundTracker.GetSystemIdleState();
        // If OS input tick changed since last poll, user definitely moved mouse / pressed a key.
        if (rawInputTick != 0 && rawInputTick != _lastObservedInputTick)
        {
            _lastObservedInputTick = rawInputTick;
            _lastVerifiedActivityUtc = nowUtc;
        }

        var sinceLastActivity = nowUtc - _lastVerifiedActivityUtc;
        var threshold = TimeSpan.FromSeconds(_settings.IdleThresholdSeconds);
        var isTrulyIdle = !_lastBrowserPlaying && idleDuration >= threshold && sinceLastActivity >= threshold;
        _health.RecordSourceSignal("idle", true, isTrulyIdle ? "idle" : "active_input", nowUtc);

        // Safety net: verify live Win32 foreground app matches current engine interval in case Windows skipped a hook callback.
        if (!_engine.IsPaused && !_engine.IsLocked && !_engine.IsSleeping && !_engine.IsIdle)
        {
            var liveFg = _foregroundTracker.GetCurrentForegroundAppName();
            var trackedFg = _engine.CurrentInterval?.AppName;
            if (!string.IsNullOrWhiteSpace(liveFg) &&
                !string.Equals(liveFg, trackedFg, StringComparison.OrdinalIgnoreCase))
            {
                OnForegroundAppChanged(liveFg);
            }
        }

        // Bounded active-window revalidation for non-browser WindowTitle apps (every 60s, well inside 120s limit)
        if (!_engine.IsPaused && !_engine.IsLocked && !_engine.IsSleeping && _settings.EnableRichAppContext &&
            (nowUtc - _lastTitleRefreshUtc).TotalSeconds >= 60)
        {
            var fg = _engine.CurrentInterval?.AppName;
            if (!string.IsNullOrWhiteSpace(fg) && !EffectivePermissionEvaluator.IsBrowserApp(fg) && !_settings.IsAppExcluded(fg))
            {
                _lastTitleRefreshUtc = nowUtc;
                ScheduleContextClassification(fg, ContextSource.WindowTitle, transientTitle: null, isPassiveMedia: false, isApprovedSite: true, isPrivate: false);
            }
        }

        if (!_engine.IsPaused && !_engine.IsLocked && !_engine.IsSleeping)
        {
            if (!_engine.IsIdle && isTrulyIdle)
            {
                // Multi-signal guard (D-14): NEVER backdate IdleStarted before the last verified activity!
                var rawIdleStart = nowUtc - idleDuration;
                var idleStartedAt = rawIdleStart > _lastVerifiedActivityUtc ? rawIdleStart : _lastVerifiedActivityUtc;
                _engine.Apply(new TimelineEvent(TimelineEventKind.IdleStarted, idleStartedAt, null, "idle-check"));
                RaiseStatusChanged();
            }
            else if (_engine.IsIdle && !isTrulyIdle)
            {
                _lastVerifiedActivityUtc = nowUtc;
                var app = _foregroundTracker.GetCurrentForegroundAppName();
                _engine.Apply(new TimelineEvent(TimelineEventKind.IdleEnded, nowUtc, app, "input-resumed"));
                RaiseStatusChanged();
            }
        }

        if ((nowUtc - _lastCheckpointUtc).TotalSeconds >= _settings.CheckpointIntervalSeconds)
        {
            _engine.Apply(new TimelineEvent(TimelineEventKind.Checkpoint, nowUtc, null, "checkpoint"));
            _lastCheckpointUtc = nowUtc;

            var snap = _resourceProbe.Capture(
                idleDuration,
                _lastBrowserPlaying,
                _engine.IsPaused || _engine.IsLocked || _engine.IsSleeping);
            var (eligible, _) = ResourceGate.Evaluate(snap, _settings);
            if (eligible)
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                Task.Run(() =>
                {
                    try
                    {
                        var finding = _reflection.RunBoundedReflection(
                            today,
                            windowDays: 7,
                            () => _resourceProbe.Capture(_foregroundTracker.GetSystemIdleDuration(), _lastBrowserPlaying, _engine.IsPaused || _engine.IsLocked || _engine.IsSleeping),
                            _settings,
                            CancellationToken.None,
                            DateTimeOffset.UtcNow);
                        if (finding is not null)
                        {
                            _activityStore.InsertInboxItemIfNotDuplicate(new InboxItem
                            {
                                Kind = InboxItemKind.Reflection,
                                State = InboxItemState.Pending,
                                CreatedUtc = DateTimeOffset.UtcNow,
                                EligibleAfterUtc = DateTimeOffset.UtcNow,
                                ContextKey = $"reflection:{finding.PeriodKey}:{finding.FindingKind}",
                                Title = "Weekly pattern check-in",
                                Message = $"{finding.Summary}\n\n{finding.Question}",
                                EvidenceSummary = finding.EvidenceSummary,
                                Uncertainty = 0.35,
                                Tone = _activityStore.GetAdaptationState().CurrentTone,
                                ProposedTargetMinutes = finding.ProposedTargetMinutes
                            }, _activityStore.DataGeneration);
                            InboxCountChanged?.Invoke(PendingInboxCount);
                        }
                    }
                    catch (Exception ex)
                    {
                        _health.RecordSourceSignal("decision", false, $"reflection_err_{ex.GetType().Name}", DateTimeOffset.UtcNow, isError: true);
                    }
                });
            }
        }
    }

    private void RaiseStatusChanged()
    {
        StatusChanged?.Invoke(CurrentStatusLabel, _settings.IsPaused);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
        _maintenanceTimer.Stop();
        _browserBridge.Dispose();
        _foregroundTracker.Dispose();
        _systemEvents.Dispose();
        _activityStore.Dispose();
    }
}
