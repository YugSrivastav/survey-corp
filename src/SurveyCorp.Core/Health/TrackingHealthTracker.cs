using System.Text.Json;

namespace SurveyCorp.Core.Health;

/// <summary>
/// Thread-safe, content-free, bounded in-memory aggregator for Tracking Health.
/// NEVER stores raw titles, URLs, OCR text, keystrokes, or screenshots.
/// </summary>
public sealed class TrackingHealthTracker
{
    private const int MaxRecentReasons = 20;
    private const int MaxLatencySamples = 128;

    private readonly object _lock = new();
    private readonly Dictionary<string, SourceState> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _recentReasons = new();
    private readonly Queue<double> _latencies = new();

    private long _received;
    private long _validated;
    private long _classified;
    private long _committed;
    private long _reconciled;
    private long _decisionEvaluated;
    private long _delivered;
    private long _pending;
    private long _filtered;
    private long _superseded;
    private long _unknown;
    private long _deduplicated;
    private long _suppressed;
    private long _dropped;
    private long _failed;
    private long _expired;
    private int _queueDepth;
    private int _queueHighWater;
    private double _lastLatencyMs;
    private DateTimeOffset? _lastVerifiedEndToEndUtc;
    private int _unresolvedErrors;

    private sealed class SourceState
    {
        public DateTimeOffset? LastSignalUtc { get; set; }
        public DateTimeOffset? LastAcceptedUtc { get; set; }
        public long AcceptedCount { get; set; }
        public long RejectedCount { get; set; }
        public string LastReason { get; set; } = "never_seen";
        public bool HasError { get; set; }
        public bool Seen { get; set; }
    }

    public static string SanitizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "none";
        // Strip anything after ':' or whitespace that could accidentally contain user content.
        var r = reason.Trim();
        var colon = r.IndexOf(':');
        if (colon > 0) r = r[..colon];
        if (r.Length > 48) r = r[..48];
        return new string(r.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
    }

    private SourceState GetOrCreate(string sourceId)
    {
        if (!_sources.TryGetValue(sourceId, out var s))
        {
            s = new SourceState();
            _sources[sourceId] = s;
        }
        return s;
    }

    public void RecordSourceSignal(string sourceId, bool accepted, string reason, DateTimeOffset nowUtc, bool isError = false)
    {
        var safeReason = SanitizeReason(reason);
        lock (_lock)
        {
            var s = GetOrCreate(sourceId);
            s.Seen = true;
            s.LastSignalUtc = nowUtc;
            s.LastReason = safeReason;
            s.HasError = isError;
            if (accepted)
            {
                s.AcceptedCount++;
                s.LastAcceptedUtc = nowUtc;
            }
            else
            {
                s.RejectedCount++;
            }
            if (isError)
            {
                _unresolvedErrors++;
                PushReason($"{sourceId}:{safeReason}");
            }
        }
    }

    public void ClearSourceError(string sourceId)
    {
        lock (_lock)
        {
            if (_sources.TryGetValue(sourceId, out var s) && s.HasError)
            {
                s.HasError = false;
                if (_unresolvedErrors > 0) _unresolvedErrors--;
            }
        }
    }

    public void PushReason(string tagAndCode)
    {
        var clean = tagAndCode.Length > 72 ? tagAndCode[..72] : tagAndCode;
        lock (_lock)
        {
            _recentReasons.Enqueue($"{DateTimeOffset.UtcNow:HH:mm:ss} {clean}");
            while (_recentReasons.Count > MaxRecentReasons)
            {
                _recentReasons.Dequeue();
            }
        }
    }

    public void RecordStage(string stage, double? latencyMs = null)
    {
        lock (_lock)
        {
            switch (stage)
            {
                case "received": _received++; break;
                case "validated": _validated++; break;
                case "classified": _classified++; break;
                case "committed":
                    _committed++;
                    _lastVerifiedEndToEndUtc = DateTimeOffset.UtcNow;
                    break;
                case "reconciled": _reconciled++; break;
                case "decision": _decisionEvaluated++; break;
                case "delivered": _delivered++; break;
                case "pending": _pending++; break;
                case "filtered": _filtered++; break;
                case "superseded": _superseded++; break;
                case "unknown": _unknown++; break;
                case "deduplicated": _deduplicated++; break;
                case "suppressed": _suppressed++; break;
                case "dropped": _dropped++; break;
                case "failed": _failed++; break;
                case "expired": _expired++; break;
            }
            if (latencyMs.HasValue && double.IsFinite(latencyMs.Value) && latencyMs.Value >= 0)
            {
                _lastLatencyMs = latencyMs.Value;
                _latencies.Enqueue(latencyMs.Value);
                while (_latencies.Count > MaxLatencySamples) _latencies.Dequeue();
            }
        }
    }

    public void SetQueueDepth(int depth)
    {
        lock (_lock)
        {
            _queueDepth = Math.Max(0, depth);
            if (_queueDepth > _queueHighWater) _queueHighWater = _queueDepth;
        }
    }

    public (bool Seen, DateTimeOffset? LastSignalUtc, DateTimeOffset? LastAcceptedUtc, long Accepted, long Rejected, string LastReason, bool HasError)
        GetSourceSnapshot(string sourceId)
    {
        lock (_lock)
        {
            if (!_sources.TryGetValue(sourceId, out var s))
                return (false, null, null, 0, 0, "never_seen", false);
            return (s.Seen, s.LastSignalUtc, s.LastAcceptedUtc, s.AcceptedCount, s.RejectedCount, s.LastReason, s.HasError);
        }
    }

    public PipelineCounters GetPipelineCounters()
    {
        lock (_lock)
        {
            double p95 = 0;
            if (_latencies.Count > 0)
            {
                var arr = _latencies.OrderBy(x => x).ToArray();
                p95 = arr[Math.Min(arr.Length - 1, (int)(0.95 * arr.Length))];
            }
            return new PipelineCounters(
                _received, _validated, _classified, _committed, _reconciled, _decisionEvaluated, _delivered,
                _pending, _filtered, _superseded, _unknown, _deduplicated, _suppressed, _dropped, _failed, _expired,
                _queueDepth, _queueHighWater, Math.Round(_lastLatencyMs, 2), Math.Round(p95, 2));
        }
    }

    public (DateTimeOffset? LastVerifiedUtc, int UnresolvedErrors, IReadOnlyList<string> RecentReasons) GetSummaryMeta()
    {
        lock (_lock)
        {
            return (_lastVerifiedEndToEndUtc, _unresolvedErrors, _recentReasons.ToArray());
        }
    }

    /// <summary>Resets diagnostic counters ONLY — NEVER deletes personal activity records.</summary>
    public void ResetDiagnostics()
    {
        lock (_lock)
        {
            _sources.Clear();
            _recentReasons.Clear();
            _latencies.Clear();
            _received = _validated = _classified = _committed = _reconciled = _decisionEvaluated = _delivered = 0;
            _pending = _filtered = _superseded = _unknown = _deduplicated = _suppressed = _dropped = _failed = _expired = 0;
            _queueDepth = _queueHighWater = _unresolvedErrors = 0;
            _lastLatencyMs = 0;
            _lastVerifiedEndToEndUtc = null;
        }
    }

    public static string BuildRedactedExportJson(TrackingHealthSnapshot snapshot)
    {
        return JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
    }
}
