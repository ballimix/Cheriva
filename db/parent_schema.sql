-- Parent Desktop Application Local Cache SQLite Schema
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS CachedDevices (
    DeviceId TEXT PRIMARY KEY,
    DeviceName TEXT NOT NULL,
    IsOnline INTEGER NOT NULL DEFAULT 0,
    SessionState TEXT NOT NULL DEFAULT 'Unknown',
    LastSeenUtc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS CachedDailyUsage (
    DeviceId TEXT NOT NULL,
    UsageDate TEXT NOT NULL,
    ProcessName TEXT NOT NULL,
    TotalSeconds INTEGER NOT NULL,
    LaunchCount INTEGER NOT NULL DEFAULT 1,
    PRIMARY KEY (DeviceId, UsageDate, ProcessName)
);

CREATE TABLE IF NOT EXISTS CachedPowerEvents (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    DeviceId TEXT NOT NULL,
    EventType TEXT NOT NULL,
    TimestampUtc TEXT NOT NULL,
    SessionDurationSeconds INTEGER NULL,
    Details TEXT NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS IX_CachedPowerEvents_DeviceTime
    ON CachedPowerEvents (DeviceId, TimestampUtc DESC);

CREATE TABLE IF NOT EXISTS ParentSettings (
    Key TEXT PRIMARY KEY,
    Value TEXT NOT NULL
);
