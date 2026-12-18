-- Secure Relay Server SQLite Schema
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS ParentAccounts (
    AccountId TEXT PRIMARY KEY,
    Email TEXT NOT NULL UNIQUE,
    PasswordHash TEXT NOT NULL,
    PasswordSalt TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS Devices (
    DeviceId TEXT PRIMARY KEY,
    ParentAccountId TEXT NOT NULL,
    DeviceName TEXT NOT NULL,
    OsVersion TEXT NOT NULL DEFAULT '',
    PublicKeyPem TEXT NOT NULL,
    RefreshTokenHash TEXT NOT NULL,
    IsOnline INTEGER NOT NULL DEFAULT 0,
    SessionState TEXT NOT NULL DEFAULT 'Unknown' CHECK (SessionState IN ('Unknown', 'Locked', 'Unlocked')),
    LastSeenUtc TEXT NOT NULL,
    PairedUtc TEXT NOT NULL,
    FOREIGN KEY (ParentAccountId) REFERENCES ParentAccounts(AccountId) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS IX_Devices_ParentAccountId
    ON Devices (ParentAccountId);

CREATE TABLE IF NOT EXISTS PairingCodes (
    Code TEXT PRIMARY KEY,
    ParentAccountId TEXT NOT NULL,
    CreatedUtc TEXT NOT NULL,
    ExpiresUtc TEXT NOT NULL,
    IsUsed INTEGER NOT NULL DEFAULT 0,
    UsedUtc TEXT NULL,
    FOREIGN KEY (ParentAccountId) REFERENCES ParentAccounts(AccountId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS RemoteSessions (
    SessionId TEXT PRIMARY KEY,
    DeviceId TEXT NOT NULL,
    ParentAccountId TEXT NOT NULL,
    Mode TEXT NOT NULL CHECK (Mode IN ('ViewOnly', 'Interactive')),
    Status TEXT NOT NULL CHECK (Status IN ('PendingConsent', 'Active', 'Denied', 'Ended', 'RevokedOnLock')),
    RequestedUtc TEXT NOT NULL,
    ApprovedUtc TEXT NULL,
    EndedUtc TEXT NULL,
    FOREIGN KEY (DeviceId) REFERENCES Devices(DeviceId) ON DELETE CASCADE,
    FOREIGN KEY (ParentAccountId) REFERENCES ParentAccounts(AccountId) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS AuditLogs (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    TimestampUtc TEXT NOT NULL,
    ActorRole TEXT NOT NULL,
    ActorId TEXT NOT NULL,
    DeviceId TEXT NULL,
    Action TEXT NOT NULL,
    Outcome TEXT NOT NULL,
    Details TEXT NOT NULL DEFAULT '',
    IpAddress TEXT NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS IX_AuditLogs_TimestampUtc
    ON AuditLogs (TimestampUtc DESC);
