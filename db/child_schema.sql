-- Child-Side Background Agent SQLite Schema (7-Day Rolling Retention)
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS AppUsageRecords (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    ProcessName TEXT NOT NULL,
    ExecutablePath TEXT NOT NULL DEFAULT '',
    WindowTitle TEXT NOT NULL DEFAULT '',
    StartUtc TEXT NOT NULL,          -- ISO-8601 UTC
    EndUtc TEXT NOT NULL,            -- ISO-8601 UTC
    DurationSeconds INTEGER NOT NULL CHECK (DurationSeconds >= 0),
    UsageDate TEXT NOT NULL          -- YYYY-MM-DD (local or UTC day bucket)
);

CREATE INDEX IF NOT EXISTS IX_AppUsageRecords_UsageDate
    ON AppUsageRecords (UsageDate);

CREATE INDEX IF NOT EXISTS IX_AppUsageRecords_StartUtc
    ON AppUsageRecords (StartUtc);

CREATE TABLE IF NOT EXISTS PowerEvents (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    EventType TEXT NOT NULL CHECK (EventType IN ('Startup', 'Shutdown', 'UnexpectedShutdown', 'OnlineHeartbeat')),
    TimestampUtc TEXT NOT NULL,      -- ISO-8601 UTC
    SessionDurationSeconds INTEGER NULL,
    Details TEXT NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS IX_PowerEvents_TimestampUtc
    ON PowerEvents (TimestampUtc);

CREATE TABLE IF NOT EXISTS AgentState (
    Key TEXT PRIMARY KEY,
    Value TEXT NOT NULL,
    UpdatedUtc TEXT NOT NULL
);
