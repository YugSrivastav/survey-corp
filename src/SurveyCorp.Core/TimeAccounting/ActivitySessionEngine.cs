using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;

namespace SurveyCorp.Core.TimeAccounting;

/// <summary>
/// Deterministic, thread-safe state machine that converts OS/app events into
/// non-overlapping factual activity intervals persisted to an IActivityStore.
/// </summary>
public sealed class ActivitySessionEngine
{
    private readonly IActivityStore _store;
    private readonly object _gate = new();

    private ActivityInterval? _current;
    private string? _lastForegroundApp;
    private bool _isPaused;
    private bool _isLocked;
    private bool _isSleeping;
    private bool _isIdle;
    private Func<string?, bool> _isExcluded;

    public ActivitySessionEngine(IActivityStore store, Func<string?, bool>? isExcluded = null, bool initialPaused = false)
    {
        _store = store;
        _isExcluded = isExcluded ?? (_ => false);
        _isPaused = initialPaused;
    }

    public ActivityInterval? CurrentInterval
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _isPaused;
            }
        }
    }

    public bool IsIdle
    {
        get
        {
            lock (_gate)
            {
                return _isIdle;
            }
        }
    }

    public bool IsLocked
    {
        get
        {
            lock (_gate)
            {
                return _isLocked;
            }
        }
    }

    public bool IsSleeping
    {
        get
        {
            lock (_gate)
            {
                return _isSleeping;
            }
        }
    }

    public string CurrentStatusLabel
    {
        get
        {
            lock (_gate)
            {
                if (_isSleeping) return "Sleeping";
                if (_isLocked) return "Locked";
                if (_isPaused) return "Paused";
                if (_isIdle) return "Idle (estimate)";
                if (_current?.State == ActivityState.Excluded) return "Excluded";
                return "Active";
            }
        }
    }

    public void UpdateExclusionPredicate(Func<string?, bool> isExcluded, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            _isExcluded = isExcluded;
            if (_current is null)
            {
                return;
            }

            if (_current.State is ActivityState.Active or ActivityState.Excluded)
            {
                var utc = EnsureUtc(nowUtc);
                TransitionToDesiredState(utc, "exclusions-changed");
            }
        }
    }

    /// <summary>
    /// Closes any unclosed intervals left behind by a previous crash or unexpected termination.
    /// Each open interval is closed at its LAST checkpointed EndUtc (never 'now'),
    /// ensuring an overnight crash or power-off gap is never credited as work.
    /// </summary>
    public int RecoverOpenIntervals()
    {
        lock (_gate)
        {
            var open = _store.GetOpenIntervals();
            foreach (var interval in open)
            {
                var safeEnd = interval.EndUtc < interval.StartUtc ? interval.StartUtc : interval.EndUtc;
                _store.UpdateIntervalEnd(interval.Id, safeEnd, isClosed: true, evidenceSource: "crash-recovery");
            }

            _current = null;
            return open.Count;
        }
    }

    public void Apply(TimelineEvent ev)
    {
        lock (_gate)
        {
            var ts = EnsureUtc(ev.TimestampUtc);
            var source = ev.EvidenceSource ?? ev.Kind.ToString().ToLowerInvariant();

            switch (ev.Kind)
            {
                case TimelineEventKind.TrackingStarted:
                {
                    if (!string.IsNullOrWhiteSpace(ev.AppName))
                    {
                        _lastForegroundApp = AppNameNormalizer.Normalize(ev.AppName);
                    }

                    if (_current is not null)
                    {
                        CloseCurrentAt(ClampNotBefore(ts, _current.StartUtc), source);
                    }

                    OpenDesiredInterval(ts, source);
                    break;
                }

                case TimelineEventKind.ForegroundChanged:
                {
                    var normalized = AppNameNormalizer.Normalize(ev.AppName);
                    if (normalized is not null)
                    {
                        _lastForegroundApp = normalized;
                    }

                    // Do not interrupt sleep, lock, or explicit pause with foreground updates.
                    if (_isSleeping || _isLocked || _isPaused)
                    {
                        AdvanceCheckpointIfNeeded(ts);
                        return;
                    }

                    // If currently idle, a foreground switch implies activity resumed.
                    if (_isIdle)
                    {
                        _isIdle = false;
                    }

                    TransitionToDesiredState(ts, source);
                    break;
                }

                case TimelineEventKind.IdleStarted:
                {
                    if (_isSleeping || _isLocked || _isPaused)
                    {
                        return;
                    }

                    if (_isIdle)
                    {
                        AdvanceCheckpointIfNeeded(ts);
                        return;
                    }

                    _isIdle = true;

                    if (_current is not null && _current.State == ActivityState.Active)
                    {
                        var splitAt = ClampNotBefore(ts, _current.StartUtc);
                        if (splitAt <= _current.StartUtc)
                        {
                            // Entire current interval falls inside the idle estimate window.
                            _store.UpdateIntervalStateAndEnd(
                                _current.Id,
                                ActivityState.IdleEstimate,
                                appName: null,
                                endUtc: _current.EndUtc < splitAt ? splitAt : _current.EndUtc,
                                isClosed: false,
                                evidenceSource: source);
                            _current = _current with
                            {
                                State = ActivityState.IdleEstimate,
                                AppName = null,
                                EndUtc = _current.EndUtc < splitAt ? splitAt : _current.EndUtc,
                                EvidenceSource = source
                            };
                        }
                        else
                        {
                            // Split active interval at idle boundary so both durations are exact.
                            CloseCurrentAt(splitAt, source);
                            OpenInterval(splitAt, ActivityState.IdleEstimate, null, source);
                        }
                    }
                    else
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.IdleEnded:
                {
                    if (!_isIdle)
                    {
                        AdvanceCheckpointIfNeeded(ts);
                        return;
                    }

                    _isIdle = false;
                    if (!string.IsNullOrWhiteSpace(ev.AppName))
                    {
                        _lastForegroundApp = AppNameNormalizer.Normalize(ev.AppName);
                    }

                    if (!_isSleeping && !_isLocked && !_isPaused)
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.Paused:
                {
                    _isPaused = true;
                    _isIdle = false;
                    if (!_isSleeping && !_isLocked)
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.Resumed:
                {
                    _isPaused = false;
                    _isIdle = false;
                    if (!string.IsNullOrWhiteSpace(ev.AppName))
                    {
                        _lastForegroundApp = AppNameNormalizer.Normalize(ev.AppName);
                    }

                    if (!_isSleeping && !_isLocked)
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.SessionLocked:
                {
                    _isLocked = true;
                    _isIdle = false;
                    if (!_isSleeping)
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.SessionUnlocked:
                {
                    _isLocked = false;
                    _isIdle = false;
                    if (!string.IsNullOrWhiteSpace(ev.AppName))
                    {
                        _lastForegroundApp = AppNameNormalizer.Normalize(ev.AppName);
                    }

                    if (!_isSleeping)
                    {
                        TransitionToDesiredState(ts, source);
                    }

                    break;
                }

                case TimelineEventKind.SystemSuspended:
                {
                    _isSleeping = true;
                    _isIdle = false;
                    TransitionToDesiredState(ts, source);
                    break;
                }

                case TimelineEventKind.SystemResumed:
                {
                    _isSleeping = false;
                    _isIdle = false;
                    if (!string.IsNullOrWhiteSpace(ev.AppName))
                    {
                        _lastForegroundApp = AppNameNormalizer.Normalize(ev.AppName);
                    }

                    TransitionToDesiredState(ts, source);
                    break;
                }

                case TimelineEventKind.Checkpoint:
                {
                    AdvanceCheckpointIfNeeded(ts);
                    break;
                }

                case TimelineEventKind.Shutdown:
                {
                    if (_current is not null)
                    {
                        var end = ClampNotBefore(ts, _current.StartUtc);
                        CloseCurrentAt(end, source);
                    }

                    break;
                }

                case TimelineEventKind.ExclusionsChanged:
                {
                    TransitionToDesiredState(ts, source);
                    break;
                }
            }
        }
    }

    public void ResetInMemoryState(bool isPaused)
    {
        lock (_gate)
        {
            _current = null;
            _isPaused = isPaused;
            _isLocked = false;
            _isSleeping = false;
            _isIdle = false;
            _lastForegroundApp = null;
        }
    }

    private void TransitionToDesiredState(DateTimeOffset ts, string source)
    {
        var (desiredState, desiredApp) = ResolveDesiredState();

        if (_current is not null &&
            _current.State == desiredState &&
            string.Equals(_current.AppName, desiredApp, StringComparison.OrdinalIgnoreCase))
        {
            AdvanceCheckpointIfNeeded(ts);
            return;
        }

        var safeTs = _current is null ? ts : ClampNotBefore(ts, _current.StartUtc);

        if (_current is not null)
        {
            // Prevent zero-length spam when rapid overlapping events share the exact same timestamp.
            if (safeTs <= _current.StartUtc)
            {
                _store.UpdateIntervalStateAndEnd(_current.Id, desiredState, desiredApp, safeTs, isClosed: false, evidenceSource: source);
                _current = _current with
                {
                    State = desiredState,
                    AppName = desiredApp,
                    EndUtc = safeTs,
                    EvidenceSource = source
                };
                return;
            }

            CloseCurrentAt(safeTs, source);
        }

        OpenInterval(safeTs, desiredState, desiredApp, source);
    }

    private void OpenDesiredInterval(DateTimeOffset ts, string source)
    {
        var (desiredState, desiredApp) = ResolveDesiredState();
        OpenInterval(ts, desiredState, desiredApp, source);
    }

    private (ActivityState State, string? AppName) ResolveDesiredState()
    {
        if (_isSleeping) return (ActivityState.Sleeping, null);
        if (_isLocked) return (ActivityState.Locked, null);
        if (_isPaused) return (ActivityState.Paused, null);
        if (_isIdle) return (ActivityState.IdleEstimate, null);

        if (_isExcluded(_lastForegroundApp))
        {
            // Explicitly discard app identity for excluded intervals.
            return (ActivityState.Excluded, null);
        }

        if (string.IsNullOrWhiteSpace(_lastForegroundApp))
        {
            return (ActivityState.Untracked, null);
        }

        return (ActivityState.Active, _lastForegroundApp);
    }

    private void AdvanceCheckpointIfNeeded(DateTimeOffset ts)
    {
        if (_current is null)
        {
            return;
        }

        if (ts > _current.EndUtc)
        {
            _store.UpdateIntervalEnd(_current.Id, ts, isClosed: false);
            _current = _current with { EndUtc = ts };
        }
    }

    private void OpenInterval(DateTimeOffset startUtc, ActivityState state, string? appName, string source)
    {
        var interval = new ActivityInterval
        {
            StartUtc = startUtc,
            EndUtc = startUtc,
            State = state,
            AppName = state == ActivityState.Active ? appName : null,
            EvidenceSource = source,
            IsClosed = false
        };

        var id = _store.InsertInterval(interval);
        _current = interval with { Id = id };
    }

    private void CloseCurrentAt(DateTimeOffset endUtc, string source)
    {
        if (_current is null)
        {
            return;
        }

        var safeEnd = ClampNotBefore(endUtc, _current.StartUtc);
        if (safeEnd < _current.EndUtc)
        {
            // Guard against backwards clock jumps so we never erase already-recorded time.
            safeEnd = _current.EndUtc;
        }

        _store.UpdateIntervalEnd(_current.Id, safeEnd, isClosed: true);
        _current = null;
    }

    private static DateTimeOffset ClampNotBefore(DateTimeOffset value, DateTimeOffset min) =>
        value < min ? min : value;

    private static DateTimeOffset EnsureUtc(DateTimeOffset value) => value.ToUniversalTime();
}
