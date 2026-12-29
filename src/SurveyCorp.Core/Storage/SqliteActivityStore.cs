using Microsoft.Data.Sqlite;
using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Storage;

/// <summary>
/// Compact local SQLite store for factual activity intervals, contextual observations,
/// goals, corrections, learned preferences, inbox items, adaptive reminders, and reflections.
/// Uses WAL mode for crash safety and low write overhead.
/// </summary>
public sealed class SqliteActivityStore : IActivityStore, IDisposable
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly object _gate = new();
    private long _dataGeneration;

    public SqliteActivityStore(string databasePath)
    {
        _databasePath = databasePath;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        };
        _connectionString = builder.ToString();
    }

    public string DatabasePath => _databasePath;

    /// <summary>
    /// Incremented on every full deletion so in-flight background workers never restore deleted data.
    /// </summary>
    public long DataGeneration => Interlocked.Read(ref _dataGeneration);

    public int GetSchemaVersion()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            return SqliteSchemaMigrator.GetSchemaVersion(conn);
        }
    }

    public void Initialize()
    {
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var conn = OpenConnection();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                """;
            pragma.ExecuteNonQuery();

            SqliteSchemaMigrator.MigrateToLatest(conn);
        }
    }

    public long InsertInterval(ActivityInterval interval)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO activity_intervals (start_utc, end_utc, state, app_name, evidence_source, is_closed)
                VALUES ($startUtc, $endUtc, $state, $appName, $evidenceSource, $isClosed);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$startUtc", FormatUtc(interval.StartUtc));
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(interval.EndUtc));
            cmd.Parameters.AddWithValue("$state", (int)interval.State);
            cmd.Parameters.AddWithValue("$appName", (object?)interval.AppName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$evidenceSource", interval.EvidenceSource);
            cmd.Parameters.AddWithValue("$isClosed", interval.IsClosed ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public void UpdateIntervalEnd(long id, DateTimeOffset endUtc, bool isClosed, string? evidenceSource = null)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (evidenceSource is null)
            {
                cmd.CommandText = """
                    UPDATE activity_intervals
                    SET end_utc = $endUtc, is_closed = $isClosed
                    WHERE id = $id;
                    """;
            }
            else
            {
                cmd.CommandText = """
                    UPDATE activity_intervals
                    SET end_utc = $endUtc, is_closed = $isClosed, evidence_source = $evidenceSource
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$evidenceSource", evidenceSource);
            }

            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            cmd.Parameters.AddWithValue("$isClosed", isClosed ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateIntervalStateAndEnd(
        long id,
        ActivityState state,
        string? appName,
        DateTimeOffset endUtc,
        bool isClosed,
        string? evidenceSource = null)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE activity_intervals
                SET state = $state,
                    app_name = $appName,
                    end_utc = $endUtc,
                    is_closed = $isClosed,
                    evidence_source = COALESCE($evidenceSource, evidence_source)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$state", (int)state);
            cmd.Parameters.AddWithValue("$appName", (object?)appName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            cmd.Parameters.AddWithValue("$isClosed", isClosed ? 1 : 0);
            cmd.Parameters.AddWithValue("$evidenceSource", (object?)evidenceSource ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ActivityInterval> GetOpenIntervals()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, start_utc, end_utc, state, app_name, evidence_source, is_closed
                FROM activity_intervals
                WHERE is_closed = 0
                ORDER BY start_utc ASC, id ASC;
                """;
            return ReadIntervals(cmd);
        }
    }

    public IReadOnlyList<ActivityInterval> GetIntervalsOverlapping(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, start_utc, end_utc, state, app_name, evidence_source, is_closed
                FROM activity_intervals
                WHERE end_utc > $startUtc AND start_utc < $endUtc
                ORDER BY start_utc ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$startUtc", FormatUtc(startUtc));
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            return ReadIntervals(cmd);
        }
    }

    public void DeleteAllActivityData()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _dataGeneration);
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM context_observations;
                DELETE FROM interval_corrections;
                DELETE FROM activity_intervals;
                DELETE FROM learned_preferences;
                DELETE FROM daily_summaries;
                DELETE FROM inbox_items;
                DELETE FROM reminder_events;
                DELETE FROM reflection_jobs;
                DELETE FROM reflection_findings;
                DELETE FROM sqlite_sequence WHERE name IN (
                    'activity_intervals', 'interval_corrections', 'context_observations',
                    'learned_preferences', 'inbox_items', 'reminder_events',
                    'reflection_jobs', 'reflection_findings'
                );
                VACUUM;
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteLearnedAssociations()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _dataGeneration);
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM learned_preferences;
                DELETE FROM reflection_findings;
                DELETE FROM reflection_jobs;
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public void InsertCorrection(IntervalCorrection correction)
    {
        InsertCorrectionReturningId(correction);
    }

    public long InsertCorrectionReturningId(IntervalCorrection correction)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO interval_corrections (
                    interval_id, created_utc, label, note,
                    start_utc, end_utc, previous_category, corrected_category,
                    previous_topic, corrected_topic, remember_preference, is_undone, undone_utc
                )
                VALUES (
                    $intervalId, $createdUtc, $label, $note,
                    $startUtc, $endUtc, $prevCat, $corrCat,
                    $prevTopic, $corrTopic, $remember, $isUndone, $undoneUtc
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$intervalId", correction.IntervalId);
            cmd.Parameters.AddWithValue("$createdUtc", FormatUtc(correction.CreatedUtc));
            cmd.Parameters.AddWithValue("$label", correction.Label);
            cmd.Parameters.AddWithValue("$note", (object?)correction.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$startUtc", correction.StartUtc.HasValue ? FormatUtc(correction.StartUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$endUtc", correction.EndUtc.HasValue ? FormatUtc(correction.EndUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$prevCat", correction.PreviousCategory.HasValue ? (int)correction.PreviousCategory.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$corrCat", correction.CorrectedCategory.HasValue ? (int)correction.CorrectedCategory.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$prevTopic", (object?)correction.PreviousTopic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$corrTopic", (object?)correction.CorrectedTopic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$remember", correction.RememberPreference ? 1 : 0);
            cmd.Parameters.AddWithValue("$isUndone", correction.IsUndone ? 1 : 0);
            cmd.Parameters.AddWithValue("$undoneUtc", correction.UndoneUtc.HasValue ? FormatUtc(correction.UndoneUtc.Value) : DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public void UndoCorrection(long correctionId, DateTimeOffset undoneUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE interval_corrections
                SET is_undone = 1, undone_utc = $undoneUtc
                WHERE id = $id;
                UPDATE learned_preferences
                SET is_active = 0
                WHERE source_correction_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", correctionId);
            cmd.Parameters.AddWithValue("$undoneUtc", FormatUtc(undoneUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<IntervalCorrection> GetCorrectionsForInterval(long intervalId)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, interval_id, created_utc, label, note,
                       start_utc, end_utc, previous_category, corrected_category,
                       previous_topic, corrected_topic, remember_preference, is_undone, undone_utc
                FROM interval_corrections
                WHERE interval_id = $intervalId
                ORDER BY created_utc ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$intervalId", intervalId);
            return ReadCorrections(cmd);
        }
    }

    public IReadOnlyList<IntervalCorrection> GetActiveCorrectionsOverlapping(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, interval_id, created_utc, label, note,
                       start_utc, end_utc, previous_category, corrected_category,
                       previous_topic, corrected_topic, remember_preference, is_undone, undone_utc
                FROM interval_corrections
                WHERE is_undone = 0
                  AND ((end_utc IS NULL AND created_utc >= $startUtc AND created_utc <= $endUtc)
                       OR (end_utc IS NOT NULL AND end_utc > $startUtc AND start_utc < $endUtc))
                ORDER BY created_utc DESC, id DESC;
                """;
            cmd.Parameters.AddWithValue("$startUtc", FormatUtc(startUtc));
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            return ReadCorrections(cmd);
        }
    }

    // --- Context Observations ---

    public long InsertObservation(ContextObservation obs, long? expectedGeneration = null)
    {
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration.Value != DataGeneration)
            {
                return -1;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO context_observations (
                    interval_id, start_utc, end_utc, app_name, source, category,
                    coarse_topic, uncertainty, is_passive_media, goal_id, evidence_summary, created_utc
                )
                VALUES (
                    $intervalId, $startUtc, $endUtc, $appName, $source, $category,
                    $coarseTopic, $uncertainty, $isPassiveMedia, $goalId, $evidenceSummary, $createdUtc
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$intervalId", obs.IntervalId.HasValue ? obs.IntervalId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$startUtc", FormatUtc(obs.StartUtc));
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(obs.EndUtc));
            cmd.Parameters.AddWithValue("$appName", (object?)obs.AppName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", (int)obs.Source);
            cmd.Parameters.AddWithValue("$category", (int)obs.Category);
            cmd.Parameters.AddWithValue("$coarseTopic", obs.CoarseTopic);
            cmd.Parameters.AddWithValue("$uncertainty", obs.Uncertainty);
            cmd.Parameters.AddWithValue("$isPassiveMedia", obs.IsPassiveMedia ? 1 : 0);
            cmd.Parameters.AddWithValue("$goalId", obs.GoalId.HasValue ? obs.GoalId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$evidenceSummary", obs.EvidenceSummary);
            cmd.Parameters.AddWithValue("$createdUtc", FormatUtc(obs.CreatedUtc));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public void CloseObservation(long obsId, DateTimeOffset endUtc)
    {
        if (obsId <= 0) return;
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE context_observations
                SET end_utc = $endUtc
                WHERE id = $id AND end_utc > $endUtc AND start_utc < $endUtc;
                """;
            cmd.Parameters.AddWithValue("$id", obsId);
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ContextObservation> GetObservationsOverlapping(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, interval_id, start_utc, end_utc, app_name, source, category,
                       coarse_topic, uncertainty, is_passive_media, goal_id, evidence_summary, created_utc
                FROM context_observations
                WHERE end_utc > $startUtc AND start_utc < $endUtc
                ORDER BY start_utc ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$startUtc", FormatUtc(startUtc));
            cmd.Parameters.AddWithValue("$endUtc", FormatUtc(endUtc));
            var list = new List<ContextObservation>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ContextObservation
                {
                    Id = reader.GetInt64(0),
                    IntervalId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    StartUtc = ParseUtc(reader.GetString(2)),
                    EndUtc = ParseUtc(reader.GetString(3)),
                    AppName = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Source = (ContextSource)reader.GetInt32(5),
                    Category = (ActivityCategory)reader.GetInt32(6),
                    CoarseTopic = reader.GetString(7),
                    Uncertainty = reader.GetDouble(8),
                    IsPassiveMedia = reader.GetInt32(9) != 0,
                    GoalId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                    EvidenceSummary = reader.GetString(11),
                    CreatedUtc = ParseUtc(reader.GetString(12))
                });
            }

            return list;
        }
    }

    // --- Goals ---

    public long UpsertGoal(GoalItem goal)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (goal.Id == 0)
            {
                cmd.CommandText = """
                    INSERT INTO goals (
                        title, kind, target_date, target_minutes, intended_work_windows,
                        planned_break_minutes, status, parent_ambition_id, created_utc, updated_utc
                    )
                    VALUES (
                        $title, $kind, $targetDate, $targetMinutes, $workWindows,
                        $breakMinutes, $status, $parentId, $createdUtc, $updatedUtc
                    );
                    SELECT last_insert_rowid();
                    """;
            }
            else
            {
                cmd.CommandText = """
                    UPDATE goals
                    SET title = $title, kind = $kind, target_date = $targetDate,
                        target_minutes = $targetMinutes, intended_work_windows = $workWindows,
                        planned_break_minutes = $breakMinutes, status = $status,
                        parent_ambition_id = $parentId, updated_utc = $updatedUtc
                    WHERE id = $id;
                    SELECT $id;
                    """;
                cmd.Parameters.AddWithValue("$id", goal.Id);
            }

            cmd.Parameters.AddWithValue("$title", goal.Title.Trim());
            cmd.Parameters.AddWithValue("$kind", (int)goal.Kind);
            cmd.Parameters.AddWithValue("$targetDate", goal.TargetDate.HasValue ? goal.TargetDate.Value.ToString("yyyy-MM-dd") : DBNull.Value);
            cmd.Parameters.AddWithValue("$targetMinutes", goal.TargetMinutes.HasValue ? goal.TargetMinutes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$workWindows", (object?)goal.IntendedWorkWindows ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$breakMinutes", goal.PlannedBreakMinutes.HasValue ? goal.PlannedBreakMinutes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$status", (int)goal.Status);
            cmd.Parameters.AddWithValue("$parentId", goal.ParentAmbitionId.HasValue ? goal.ParentAmbitionId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$createdUtc", FormatUtc(goal.CreatedUtc));
            cmd.Parameters.AddWithValue("$updatedUtc", FormatUtc(goal.UpdatedUtc));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public IReadOnlyList<GoalItem> GetGoals(bool includeArchived = false)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = includeArchived
                ? "SELECT id, title, kind, target_date, target_minutes, intended_work_windows, planned_break_minutes, status, parent_ambition_id, created_utc, updated_utc FROM goals ORDER BY kind ASC, target_date DESC, id DESC;"
                : "SELECT id, title, kind, target_date, target_minutes, intended_work_windows, planned_break_minutes, status, parent_ambition_id, created_utc, updated_utc FROM goals WHERE status != 3 ORDER BY kind ASC, target_date DESC, id DESC;";
            var list = new List<GoalItem>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new GoalItem
                {
                    Id = reader.GetInt64(0),
                    Title = reader.GetString(1),
                    Kind = (GoalKind)reader.GetInt32(2),
                    TargetDate = reader.IsDBNull(3) ? null : DateOnly.Parse(reader.GetString(3)),
                    TargetMinutes = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    IntendedWorkWindows = reader.IsDBNull(5) ? null : reader.GetString(5),
                    PlannedBreakMinutes = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    Status = (GoalStatus)reader.GetInt32(7),
                    ParentAmbitionId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    CreatedUtc = ParseUtc(reader.GetString(9)),
                    UpdatedUtc = ParseUtc(reader.GetString(10))
                });
            }

            return list;
        }
    }

    public void DeleteGoal(long id)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM goals WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // --- Learned Preferences ---

    public long InsertPreference(LearnedPreference pref)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO learned_preferences (
                    app_name, coarse_topic, source, preferred_category, confidence,
                    evidence_count, last_confirmed_utc, source_correction_id, is_active
                )
                VALUES (
                    $appName, $topic, $source, $prefCat, $conf,
                    $count, $lastConfirmed, $corrId, $active
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$appName", (object?)pref.AppName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$topic", pref.CoarseTopic);
            cmd.Parameters.AddWithValue("$source", (int)pref.Source);
            cmd.Parameters.AddWithValue("$prefCat", (int)pref.PreferredCategory);
            cmd.Parameters.AddWithValue("$conf", pref.Confidence);
            cmd.Parameters.AddWithValue("$count", pref.EvidenceCount);
            cmd.Parameters.AddWithValue("$lastConfirmed", FormatUtc(pref.LastConfirmedUtc));
            cmd.Parameters.AddWithValue("$corrId", pref.SourceCorrectionId.HasValue ? pref.SourceCorrectionId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$active", pref.IsActive ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public IReadOnlyList<LearnedPreference> GetActivePreferences()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, app_name, coarse_topic, source, preferred_category, confidence,
                       evidence_count, last_confirmed_utc, source_correction_id, is_active
                FROM learned_preferences
                WHERE is_active = 1
                ORDER BY last_confirmed_utc DESC, id DESC;
                """;
            var list = new List<LearnedPreference>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new LearnedPreference
                {
                    Id = reader.GetInt64(0),
                    AppName = reader.IsDBNull(1) ? null : reader.GetString(1),
                    CoarseTopic = reader.GetString(2),
                    Source = (ContextSource)reader.GetInt32(3),
                    PreferredCategory = (ActivityCategory)reader.GetInt32(4),
                    Confidence = reader.GetDouble(5),
                    EvidenceCount = reader.GetInt32(6),
                    LastConfirmedUtc = ParseUtc(reader.GetString(7)),
                    SourceCorrectionId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    IsActive = reader.GetInt32(9) != 0
                });
            }

            return list;
        }
    }

    public void ForgetPreference(long id)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE learned_preferences SET is_active = 0 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // --- Daily Summaries ---

    public void UpsertDailySummary(DailySummary summary, long? expectedGeneration = null)
    {
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration.Value != DataGeneration)
            {
                return;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO daily_summaries (
                    local_date, learning_seconds, building_seconds, entertainment_seconds,
                    other_seconds, unknown_seconds, coverage_ratio, goal_id, updated_utc
                )
                VALUES (
                    $date, $learn, $build, $ent, $other, $unk, $cov, $goalId, $updated
                );
                """;
            cmd.Parameters.AddWithValue("$date", summary.LocalDate.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$learn", summary.LearningSeconds);
            cmd.Parameters.AddWithValue("$build", summary.BuildingSeconds);
            cmd.Parameters.AddWithValue("$ent", summary.EntertainmentSeconds);
            cmd.Parameters.AddWithValue("$other", summary.OtherSeconds);
            cmd.Parameters.AddWithValue("$unk", summary.UnknownSeconds);
            cmd.Parameters.AddWithValue("$cov", summary.CoverageRatio);
            cmd.Parameters.AddWithValue("$goalId", summary.GoalId.HasValue ? summary.GoalId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$updated", FormatUtc(summary.UpdatedUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<DailySummary> GetDailySummaries(DateOnly startDate, DateOnly endDate)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT local_date, learning_seconds, building_seconds, entertainment_seconds,
                       other_seconds, unknown_seconds, coverage_ratio, goal_id, updated_utc
                FROM daily_summaries
                WHERE local_date >= $start AND local_date <= $end
                ORDER BY local_date ASC;
                """;
            cmd.Parameters.AddWithValue("$start", startDate.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$end", endDate.ToString("yyyy-MM-dd"));
            var list = new List<DailySummary>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new DailySummary
                {
                    LocalDate = DateOnly.Parse(reader.GetString(0)),
                    LearningSeconds = reader.GetDouble(1),
                    BuildingSeconds = reader.GetDouble(2),
                    EntertainmentSeconds = reader.GetDouble(3),
                    OtherSeconds = reader.GetDouble(4),
                    UnknownSeconds = reader.GetDouble(5),
                    CoverageRatio = reader.GetDouble(6),
                    GoalId = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                    UpdatedUtc = ParseUtc(reader.GetString(8))
                });
            }

            return list;
        }
    }

    // --- Inbox & Adaptive Policy ---

    public long? InsertInboxItemIfNotDuplicate(InboxItem item, long? expectedGeneration = null)
    {
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration.Value != DataGeneration)
            {
                return null;
            }

            using var conn = OpenConnection();
            using var dup = conn.CreateCommand();
            dup.CommandText = """
                SELECT id FROM inbox_items
                WHERE context_key = $key
                  AND state IN (0, 1, 2)
                LIMIT 1;
                """;
            dup.Parameters.AddWithValue("$key", item.ContextKey);
            if (dup.ExecuteScalar() is not null)
            {
                return null;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO inbox_items (
                    kind, state, created_utc, eligible_after_utc, expires_utc,
                    delivered_utc, answered_utc, response_kind, context_key,
                    interval_id, observation_id, goal_id, title, message,
                    evidence_summary, uncertainty, tone, proposed_target_minutes
                )
                VALUES (
                    $kind, $state, $created, $eligible, $expires,
                    $delivered, $answered, $resp, $key,
                    $intervalId, $obsId, $goalId, $title, $message,
                    $evidence, $uncertainty, $tone, $proposed
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$kind", (int)item.Kind);
            cmd.Parameters.AddWithValue("$state", (int)item.State);
            cmd.Parameters.AddWithValue("$created", FormatUtc(item.CreatedUtc));
            cmd.Parameters.AddWithValue("$eligible", FormatUtc(item.EligibleAfterUtc));
            cmd.Parameters.AddWithValue("$expires", item.ExpiresUtc.HasValue ? FormatUtc(item.ExpiresUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$delivered", item.DeliveredUtc.HasValue ? FormatUtc(item.DeliveredUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$answered", item.AnsweredUtc.HasValue ? FormatUtc(item.AnsweredUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$resp", (object?)item.ResponseKind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$key", item.ContextKey);
            cmd.Parameters.AddWithValue("$intervalId", item.IntervalId.HasValue ? item.IntervalId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$obsId", item.ObservationId.HasValue ? item.ObservationId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$goalId", item.GoalId.HasValue ? item.GoalId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$title", item.Title);
            cmd.Parameters.AddWithValue("$message", item.Message);
            cmd.Parameters.AddWithValue("$evidence", item.EvidenceSummary);
            cmd.Parameters.AddWithValue("$uncertainty", item.Uncertainty);
            cmd.Parameters.AddWithValue("$tone", (int)item.Tone);
            cmd.Parameters.AddWithValue("$proposed", item.ProposedTargetMinutes.HasValue ? item.ProposedTargetMinutes.Value : DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public IReadOnlyList<InboxItem> GetInboxItems(bool includeClosed = false)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = includeClosed
                ? "SELECT id, kind, state, created_utc, eligible_after_utc, expires_utc, delivered_utc, answered_utc, response_kind, context_key, interval_id, observation_id, goal_id, title, message, evidence_summary, uncertainty, tone, proposed_target_minutes FROM inbox_items ORDER BY created_utc DESC, id DESC LIMIT 100;"
                : "SELECT id, kind, state, created_utc, eligible_after_utc, expires_utc, delivered_utc, answered_utc, response_kind, context_key, interval_id, observation_id, goal_id, title, message, evidence_summary, uncertainty, tone, proposed_target_minutes FROM inbox_items WHERE state IN (0, 1, 2) ORDER BY eligible_after_utc ASC, id ASC;";
            var list = new List<InboxItem>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new InboxItem
                {
                    Id = reader.GetInt64(0),
                    Kind = (InboxItemKind)reader.GetInt32(1),
                    State = (InboxItemState)reader.GetInt32(2),
                    CreatedUtc = ParseUtc(reader.GetString(3)),
                    EligibleAfterUtc = ParseUtc(reader.GetString(4)),
                    ExpiresUtc = reader.IsDBNull(5) ? null : ParseUtc(reader.GetString(5)),
                    DeliveredUtc = reader.IsDBNull(6) ? null : ParseUtc(reader.GetString(6)),
                    AnsweredUtc = reader.IsDBNull(7) ? null : ParseUtc(reader.GetString(7)),
                    ResponseKind = reader.IsDBNull(8) ? null : reader.GetString(8),
                    ContextKey = reader.GetString(9),
                    IntervalId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                    ObservationId = reader.IsDBNull(11) ? null : reader.GetInt64(11),
                    GoalId = reader.IsDBNull(12) ? null : reader.GetInt64(12),
                    Title = reader.GetString(13),
                    Message = reader.GetString(14),
                    EvidenceSummary = reader.GetString(15),
                    Uncertainty = reader.GetDouble(16),
                    Tone = (ReminderTone)reader.GetInt32(17),
                    ProposedTargetMinutes = reader.IsDBNull(18) ? null : reader.GetInt32(18)
                });
            }

            return list;
        }
    }

    public void UpdateInboxItemState(long id, InboxItemState state, DateTimeOffset nowUtc, string? responseKind = null)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE inbox_items
                SET state = $state,
                    delivered_utc = CASE WHEN $state = 2 AND delivered_utc IS NULL THEN $now ELSE delivered_utc END,
                    answered_utc = CASE WHEN $state IN (3, 4, 5) THEN $now ELSE answered_utc END,
                    response_kind = COALESCE($resp, response_kind)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$state", (int)state);
            cmd.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
            cmd.Parameters.AddWithValue("$resp", (object?)responseKind ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public void RecordReminderEvent(long? inboxItemId, string eventKind, ReminderTone tone, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reminder_events (inbox_item_id, event_kind, tone, created_utc)
                VALUES ($itemId, $kind, $tone, $now);
                """;
            cmd.Parameters.AddWithValue("$itemId", inboxItemId.HasValue ? inboxItemId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", eventKind);
            cmd.Parameters.AddWithValue("$tone", (int)tone);
            cmd.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public int CountDeliveredRemindersBetween(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM inbox_items
                WHERE delivered_utc IS NOT NULL
                  AND delivered_utc >= $start AND delivered_utc < $end;
                """;
            cmd.Parameters.AddWithValue("$start", FormatUtc(startUtc));
            cmd.Parameters.AddWithValue("$end", FormatUtc(endUtc));
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public DateTimeOffset? GetLastDeliveredReminderUtc()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(delivered_utc) FROM inbox_items WHERE delivered_utc IS NOT NULL;";
            var val = cmd.ExecuteScalar() as string;
            return string.IsNullOrEmpty(val) ? null : ParseUtc(val);
        }
    }

    public AdaptationState GetAdaptationState()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT timing_delay_seconds, min_cooldown_seconds, daily_cap, current_tone,
                       consecutive_ignored, consecutive_unhelpful, last_change_reason, updated_utc
                FROM adaptation_state WHERE id = 1;
                """;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return new AdaptationState();
            }

            return new AdaptationState
            {
                TimingDelaySeconds = reader.GetInt32(0),
                MinCooldownSeconds = reader.GetInt32(1),
                DailyCap = reader.GetInt32(2),
                CurrentTone = (ReminderTone)reader.GetInt32(3),
                ConsecutiveIgnored = reader.GetInt32(4),
                ConsecutiveUnhelpful = reader.GetInt32(5),
                LastChangeReason = reader.GetString(6),
                UpdatedUtc = ParseUtc(reader.GetString(7))
            };
        }
    }

    public void SaveAdaptationState(AdaptationState state)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO adaptation_state (
                    id, timing_delay_seconds, min_cooldown_seconds, daily_cap, current_tone,
                    consecutive_ignored, consecutive_unhelpful, last_change_reason, updated_utc
                )
                VALUES (1, $delay, $cool, $cap, $tone, $ign, $unh, $reason, $updated);
                """;
            cmd.Parameters.AddWithValue("$delay", state.TimingDelaySeconds);
            cmd.Parameters.AddWithValue("$cool", state.MinCooldownSeconds);
            cmd.Parameters.AddWithValue("$cap", state.DailyCap);
            cmd.Parameters.AddWithValue("$tone", (int)state.CurrentTone);
            cmd.Parameters.AddWithValue("$ign", state.ConsecutiveIgnored);
            cmd.Parameters.AddWithValue("$unh", state.ConsecutiveUnhelpful);
            cmd.Parameters.AddWithValue("$reason", state.LastChangeReason);
            cmd.Parameters.AddWithValue("$updated", FormatUtc(state.UpdatedUtc));
            cmd.ExecuteNonQuery();
        }
    }

    // --- Reflection Jobs & Findings ---

    public void SaveReflectionJobCheckpoint(string periodKey, DateOnly startDate, DateOnly endDate, string status, DateOnly? cursorDay, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO reflection_jobs (period_key, period_start_date, period_end_date, status, cursor_day, checkpoint_utc, updated_utc)
                VALUES ($key, $start, $end, $status, $cursor, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$key", periodKey);
            cmd.Parameters.AddWithValue("$start", startDate.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$end", endDate.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$cursor", cursorDay.HasValue ? cursorDay.Value.ToString("yyyy-MM-dd") : DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
            cmd.ExecuteNonQuery();
        }
    }

    public (string Status, DateOnly? CursorDay)? GetReflectionJob(string periodKey)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status, cursor_day FROM reflection_jobs WHERE period_key = $key LIMIT 1;";
            cmd.Parameters.AddWithValue("$key", periodKey);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var status = reader.GetString(0);
            DateOnly? cursor = reader.IsDBNull(1) ? null : DateOnly.Parse(reader.GetString(1));
            return (status, cursor);
        }
    }

    public long? InsertReflectionFindingIfUnique(ReflectionFinding finding, long? expectedGeneration = null)
    {
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration.Value != DataGeneration)
            {
                return null;
            }

            using var conn = OpenConnection();
            using var check = conn.CreateCommand();
            check.CommandText = """
                SELECT id FROM reflection_findings
                WHERE period_key = $period AND finding_kind = $kind AND status != 'withdrawn'
                LIMIT 1;
                """;
            check.Parameters.AddWithValue("$period", finding.PeriodKey);
            check.Parameters.AddWithValue("$kind", finding.FindingKind);
            if (check.ExecuteScalar() is not null)
            {
                return null;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reflection_findings (
                    period_key, finding_kind, summary, question, evidence_summary,
                    sample_days, coverage_ratio, proposed_target_minutes, status, created_utc
                )
                VALUES (
                    $period, $kind, $summary, $question, $evidence,
                    $sampleDays, $coverage, $proposed, $status, $created
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$period", finding.PeriodKey);
            cmd.Parameters.AddWithValue("$kind", finding.FindingKind);
            cmd.Parameters.AddWithValue("$summary", finding.Summary);
            cmd.Parameters.AddWithValue("$question", finding.Question);
            cmd.Parameters.AddWithValue("$evidence", finding.EvidenceSummary);
            cmd.Parameters.AddWithValue("$sampleDays", finding.SampleDays);
            cmd.Parameters.AddWithValue("$coverage", finding.CoverageRatio);
            cmd.Parameters.AddWithValue("$proposed", finding.ProposedTargetMinutes.HasValue ? finding.ProposedTargetMinutes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$status", finding.Status);
            cmd.Parameters.AddWithValue("$created", FormatUtc(finding.CreatedUtc));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public IReadOnlyList<ReflectionFinding> GetReflectionFindings()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, period_key, finding_kind, summary, question, evidence_summary,
                       sample_days, coverage_ratio, proposed_target_minutes, status, created_utc
                FROM reflection_findings
                ORDER BY created_utc DESC, id DESC
                LIMIT 50;
                """;
            var list = new List<ReflectionFinding>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ReflectionFinding
                {
                    Id = reader.GetInt64(0),
                    PeriodKey = reader.GetString(1),
                    FindingKind = reader.GetString(2),
                    Summary = reader.GetString(3),
                    Question = reader.GetString(4),
                    EvidenceSummary = reader.GetString(5),
                    SampleDays = reader.GetInt32(6),
                    CoverageRatio = reader.GetDouble(7),
                    ProposedTargetMinutes = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    Status = reader.GetString(9),
                    CreatedUtc = ParseUtc(reader.GetString(10))
                });
            }

            return list;
        }
    }

    public void UpdateReflectionFindingStatus(long id, string status)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE reflection_findings SET status = $status WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static List<ActivityInterval> ReadIntervals(SqliteCommand cmd)
    {
        var list = new List<ActivityInterval>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ActivityInterval
            {
                Id = reader.GetInt64(0),
                StartUtc = ParseUtc(reader.GetString(1)),
                EndUtc = ParseUtc(reader.GetString(2)),
                State = (ActivityState)reader.GetInt32(3),
                AppName = reader.IsDBNull(4) ? null : reader.GetString(4),
                EvidenceSource = reader.GetString(5),
                IsClosed = reader.GetInt32(6) != 0
            });
        }

        return list;
    }

    private static List<IntervalCorrection> ReadCorrections(SqliteCommand cmd)
    {
        var list = new List<IntervalCorrection>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new IntervalCorrection
            {
                Id = reader.GetInt64(0),
                IntervalId = reader.GetInt64(1),
                CreatedUtc = ParseUtc(reader.GetString(2)),
                Label = reader.GetString(3),
                Note = reader.IsDBNull(4) ? null : reader.GetString(4),
                StartUtc = reader.IsDBNull(5) ? null : ParseUtc(reader.GetString(5)),
                EndUtc = reader.IsDBNull(6) ? null : ParseUtc(reader.GetString(6)),
                PreviousCategory = reader.IsDBNull(7) ? null : (ActivityCategory)reader.GetInt32(7),
                CorrectedCategory = reader.IsDBNull(8) ? null : (ActivityCategory)reader.GetInt32(8),
                PreviousTopic = reader.IsDBNull(9) ? null : reader.GetString(9),
                CorrectedTopic = reader.IsDBNull(10) ? null : reader.GetString(10),
                RememberPreference = !reader.IsDBNull(11) && reader.GetInt32(11) != 0,
                IsUndone = !reader.IsDBNull(12) && reader.GetInt32(12) != 0,
                UndoneUtc = reader.IsDBNull(13) ? null : ParseUtc(reader.GetString(13))
            });
        }

        return list;
    }

    private static string FormatUtc(DateTimeOffset dto) =>
        dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
