using Microsoft.Data.Sqlite;

namespace SurveyCorp.Core.Storage;

/// <summary>
/// Runs transactional, idempotent, versioned SQLite schema migrations using schema_meta.
/// Preserves all existing v1 intervals, settings, exclusions, and corrections.
/// </summary>
public static class SqliteSchemaMigrator
{
    public const int CurrentVersion = 3;

    public static int GetSchemaVersion(SqliteConnection conn)
    {
        using var checkTable = conn.CreateCommand();
        checkTable.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='schema_meta';";
        var exists = checkTable.ExecuteScalar() as string;
        if (string.IsNullOrEmpty(exists))
        {
            return 0;
        }

        using var getVer = conn.CreateCommand();
        getVer.CommandText = "SELECT value FROM schema_meta WHERE key = 'schema_version' LIMIT 1;";
        var raw = getVer.ExecuteScalar() as string;
        return int.TryParse(raw, out var ver) ? ver : 0;
    }

    public static void MigrateToLatest(SqliteConnection conn)
    {
        var version = GetSchemaVersion(conn);
        if (version < 1)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS activity_intervals (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    start_utc TEXT NOT NULL,
                    end_utc TEXT NOT NULL,
                    state INTEGER NOT NULL,
                    app_name TEXT NULL,
                    evidence_source TEXT NOT NULL,
                    is_closed INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_activity_intervals_range
                    ON activity_intervals (start_utc, end_utc);

                CREATE INDEX IF NOT EXISTS idx_activity_intervals_open
                    ON activity_intervals (is_closed)
                    WHERE is_closed = 0;

                CREATE TABLE IF NOT EXISTS interval_corrections (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    interval_id INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    label TEXT NOT NULL,
                    note TEXT NULL,
                    FOREIGN KEY (interval_id) REFERENCES activity_intervals(id) ON DELETE CASCADE
                );

                INSERT OR REPLACE INTO schema_meta (key, value) VALUES ('schema_version', '1');
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
            version = 1;
        }

        if (version < 2)
        {
            using var tx = conn.BeginTransaction();
            ApplyV2Migration(conn, tx);
            tx.Commit();
            version = 2;
        }

        if (version < 3)
        {
            using var tx = conn.BeginTransaction();
            ApplyV3Migration(conn, tx);
            tx.Commit();
        }
    }

    private static void ApplyV3Migration(SqliteConnection conn, SqliteTransaction tx)
    {
        // Phase 4F: Delivery reservation, target binding, summary reconciliation, and persistent behavioral profile tables.
        EnsureColumn(conn, tx, "inbox_items", "proposed_goal_id", "INTEGER NULL");
        EnsureColumn(conn, tx, "inbox_items", "proposed_goal_revision", "INTEGER NULL");
        EnsureColumn(conn, tx, "inbox_items", "prior_target_minutes", "INTEGER NULL");
        EnsureColumn(conn, tx, "inbox_items", "reserved_utc", "TEXT NULL");
        EnsureColumn(conn, tx, "inbox_items", "exposure_confirmed_utc", "TEXT NULL");
        EnsureColumn(conn, tx, "inbox_items", "response_dedupe_key", "TEXT NULL");

        EnsureColumn(conn, tx, "daily_summaries", "eligible_seconds", "REAL NOT NULL DEFAULT 0");
        EnsureColumn(conn, tx, "daily_summaries", "classified_seconds", "REAL NOT NULL DEFAULT 0");
        EnsureColumn(conn, tx, "daily_summaries", "goal_revision", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(conn, tx, "daily_summaries", "data_generation", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(conn, tx, "daily_summaries", "is_partial_day", "INTEGER NOT NULL DEFAULT 0");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS profile_facts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                fact_kind TEXT NOT NULL,
                scope_key TEXT NOT NULL,
                goal_id INTEGER NULL,
                goal_revision INTEGER NULL,
                effective_date TEXT NOT NULL,
                expiry_date TEXT NULL,
                payload_json TEXT NOT NULL,
                provenance TEXT NOT NULL,
                source_day INTEGER NULL,
                data_generation INTEGER NOT NULL DEFAULT 0,
                is_active INTEGER NOT NULL DEFAULT 1,
                created_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_profile_facts_active
                ON profile_facts (is_active, fact_kind, scope_key);

            CREATE TABLE IF NOT EXISTS pattern_candidates (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                pattern_key TEXT NOT NULL,
                goal_id INTEGER NULL,
                goal_revision INTEGER NULL,
                status TEXT NOT NULL,
                support_days_json TEXT NOT NULL,
                counter_days_json TEXT NOT NULL,
                reason TEXT NOT NULL,
                computed_utc TEXT NOT NULL,
                expiry_date TEXT NULL,
                data_generation INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS profile_snapshots (
                id INTEGER PRIMARY KEY CHECK (id IN (1, 2)),
                snapshot_json TEXT NOT NULL,
                data_generation INTEGER NOT NULL,
                policy_revision INTEGER NOT NULL,
                byte_size INTEGER NOT NULL,
                created_utc TEXT NOT NULL
            );

            INSERT OR REPLACE INTO schema_meta (key, value) VALUES ('schema_version', '3');
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV2Migration(SqliteConnection conn, SqliteTransaction tx)
    {
        // Safely extend interval_corrections without losing any v1 rows.
        EnsureColumn(conn, tx, "interval_corrections", "start_utc", "TEXT NULL");
        EnsureColumn(conn, tx, "interval_corrections", "end_utc", "TEXT NULL");
        EnsureColumn(conn, tx, "interval_corrections", "previous_category", "INTEGER NULL");
        EnsureColumn(conn, tx, "interval_corrections", "corrected_category", "INTEGER NULL");
        EnsureColumn(conn, tx, "interval_corrections", "previous_topic", "TEXT NULL");
        EnsureColumn(conn, tx, "interval_corrections", "corrected_topic", "TEXT NULL");
        EnsureColumn(conn, tx, "interval_corrections", "remember_preference", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(conn, tx, "interval_corrections", "is_undone", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(conn, tx, "interval_corrections", "undone_utc", "TEXT NULL");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS goals (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                kind INTEGER NOT NULL,
                target_date TEXT NULL,
                target_minutes INTEGER NULL,
                intended_work_windows TEXT NULL,
                planned_break_minutes INTEGER NULL,
                status INTEGER NOT NULL DEFAULT 0,
                parent_ambition_id INTEGER NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                FOREIGN KEY (parent_ambition_id) REFERENCES goals(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS context_observations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                interval_id INTEGER NULL,
                start_utc TEXT NOT NULL,
                end_utc TEXT NOT NULL,
                app_name TEXT NULL,
                source INTEGER NOT NULL,
                category INTEGER NOT NULL,
                coarse_topic TEXT NOT NULL,
                uncertainty REAL NOT NULL,
                is_passive_media INTEGER NOT NULL DEFAULT 0,
                goal_id INTEGER NULL,
                evidence_summary TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                FOREIGN KEY (interval_id) REFERENCES activity_intervals(id) ON DELETE CASCADE,
                FOREIGN KEY (goal_id) REFERENCES goals(id) ON DELETE SET NULL
            );

            CREATE INDEX IF NOT EXISTS idx_context_obs_range
                ON context_observations (start_utc, end_utc);

            CREATE INDEX IF NOT EXISTS idx_context_obs_interval
                ON context_observations (interval_id);

            CREATE TABLE IF NOT EXISTS learned_preferences (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                app_name TEXT NULL,
                coarse_topic TEXT NOT NULL,
                source INTEGER NOT NULL,
                preferred_category INTEGER NOT NULL,
                confidence REAL NOT NULL,
                evidence_count INTEGER NOT NULL DEFAULT 1,
                last_confirmed_utc TEXT NOT NULL,
                source_correction_id INTEGER NULL,
                is_active INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (source_correction_id) REFERENCES interval_corrections(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS daily_summaries (
                local_date TEXT PRIMARY KEY,
                learning_seconds REAL NOT NULL,
                building_seconds REAL NOT NULL,
                entertainment_seconds REAL NOT NULL,
                other_seconds REAL NOT NULL,
                unknown_seconds REAL NOT NULL,
                coverage_ratio REAL NOT NULL,
                goal_id INTEGER NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS inbox_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind INTEGER NOT NULL,
                state INTEGER NOT NULL,
                created_utc TEXT NOT NULL,
                eligible_after_utc TEXT NOT NULL,
                expires_utc TEXT NULL,
                delivered_utc TEXT NULL,
                answered_utc TEXT NULL,
                response_kind TEXT NULL,
                context_key TEXT NOT NULL,
                interval_id INTEGER NULL,
                observation_id INTEGER NULL,
                goal_id INTEGER NULL,
                title TEXT NOT NULL,
                message TEXT NOT NULL,
                evidence_summary TEXT NOT NULL,
                uncertainty REAL NOT NULL,
                tone INTEGER NOT NULL DEFAULT 0,
                proposed_target_minutes INTEGER NULL
            );

            CREATE INDEX IF NOT EXISTS idx_inbox_state_eligible
                ON inbox_items (state, eligible_after_utc);

            CREATE INDEX IF NOT EXISTS idx_inbox_context_key
                ON inbox_items (context_key);

            CREATE TABLE IF NOT EXISTS reminder_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                inbox_item_id INTEGER NULL,
                event_kind TEXT NOT NULL,
                tone INTEGER NOT NULL,
                created_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS adaptation_state (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                timing_delay_seconds INTEGER NOT NULL,
                min_cooldown_seconds INTEGER NOT NULL,
                daily_cap INTEGER NOT NULL,
                current_tone INTEGER NOT NULL,
                consecutive_ignored INTEGER NOT NULL DEFAULT 0,
                consecutive_unhelpful INTEGER NOT NULL DEFAULT 0,
                last_change_reason TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS reflection_jobs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                period_key TEXT UNIQUE NOT NULL,
                period_start_date TEXT NOT NULL,
                period_end_date TEXT NOT NULL,
                status TEXT NOT NULL,
                cursor_day TEXT NULL,
                checkpoint_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS reflection_findings (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                period_key TEXT NOT NULL,
                finding_kind TEXT NOT NULL,
                summary TEXT NOT NULL,
                question TEXT NOT NULL,
                evidence_summary TEXT NOT NULL,
                sample_days INTEGER NOT NULL,
                coverage_ratio REAL NOT NULL,
                proposed_target_minutes INTEGER NULL,
                status TEXT NOT NULL DEFAULT 'active',
                created_utc TEXT NOT NULL
            );

            INSERT OR IGNORE INTO adaptation_state
                (id, timing_delay_seconds, min_cooldown_seconds, daily_cap, current_tone, consecutive_ignored, consecutive_unhelpful, last_change_reason, updated_utc)
            VALUES
                (1, 120, 1800, 4, 0, 0, 0, 'Default conservative starting policy.', '2026-01-01T00:00:00.0000000Z');

            INSERT OR REPLACE INTO schema_meta (key, value) VALUES ('schema_version', '2');
            """;
        cmd.ExecuteNonQuery();
    }

    private static void EnsureColumn(SqliteConnection conn, SqliteTransaction tx, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        reader.Close();

        using var alter = conn.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }
}
