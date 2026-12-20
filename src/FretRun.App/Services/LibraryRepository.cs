// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using FretRun.Core;
using FretRun.Import;
using Microsoft.Data.Sqlite;

namespace FretRun.App.Services;

public sealed record LibrarySongEntry(
    string Id,
    string Title,
    string Artist,
    string SourcePath,
    string SourceFormat,
    string TuningName,
    double DurationSec,
    int BestScore,
    double BestAccuracy,
    int BestStars,
    bool HasRecord = false)
{
    public string DurationText => $"{(int)DurationSec / 60}:{(int)DurationSec % 60:D2}";
    public string TuningLabel => TuningName switch
    {
        "Guitar Standard Tuning" => "E Standard",
        "Guitar Dropped D Tuning" => "Drop D",
        _ => TuningName
    };
    public string ScoreText => HasRecord ? $"{BestAccuracy:F1}%" : "—";
}

public sealed record HighScoreEntry(
    long Id,
    string SongId,
    int Score,
    double AccuracyPercent,
    int MaxCombo,
    int Stars,
    string Mode,
    string PlayedUtc);

/// <summary>
/// SQLite-backed local song library and high-score store (%AppData%\FretRun\fretrun.db).
/// </summary>
public sealed class LibraryRepository
{
    private readonly string _connectionString;

    public LibraryRepository(string? customDbPath = null)
    {
        string dbPath = customDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FretRun",
            "fretrun.db");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, ForeignKeys = true }.ToString();
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Songs (
                Id TEXT PRIMARY KEY,
                Title TEXT NOT NULL,
                Artist TEXT NOT NULL,
                SourcePath TEXT NOT NULL UNIQUE,
                SourceFormat TEXT NOT NULL,
                TuningName TEXT NOT NULL,
                DurationSec REAL NOT NULL,
                AddedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS HighScores (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SongId TEXT NOT NULL,
                Score INTEGER NOT NULL,
                AccuracyPercent REAL NOT NULL,
                MaxCombo INTEGER NOT NULL,
                Stars INTEGER NOT NULL,
                Mode TEXT NOT NULL,
                PlayedUtc TEXT NOT NULL,
                FOREIGN KEY(SongId) REFERENCES Songs(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS SongTonePresets (
                SongId TEXT PRIMARY KEY,
                PresetId TEXT NOT NULL,
                CustomPresetJson TEXT NULL,
                UpdatedUtc TEXT NOT NULL,
                FOREIGN KEY(SongId) REFERENCES Songs(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS RemovedSongs (
                SourcePath TEXT PRIMARY KEY NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void SeedBuiltinCharts(string chartsDirectory)
    {
        if (!Directory.Exists(chartsDirectory))
        {
            return;
        }

        foreach (string file in Directory.GetFiles(chartsDirectory, "*.alphatex").OrderBy(f => f))
        {
            try
            {
                string full = Path.GetFullPath(file);
                if (!IsKnownPath(full))
                {
                    var song = TabImporter.LoadFromFile(full, generateBackingMidi: false);
                    UpsertSong(song, full);
                }
            }
            catch
            {
                // Skip malformed user files.
            }
        }
    }

    public LibrarySongEntry ImportAndRegisterFile(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        var song = TabImporter.LoadFromFile(full, generateBackingMidi: false);
        string id = UpsertSong(song, full);
        return GetAllSongs().First(s => s.Id == id);
    }

    public string UpsertSong(Song song, string fullPath)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT Id FROM Songs WHERE SourcePath = $path";
            check.Parameters.AddWithValue("$path", fullPath);
            if (check.ExecuteScalar() is string existingId)
            {
                using var upd = conn.CreateCommand();
                upd.CommandText = """
                    UPDATE Songs
                    SET Title = $title, Artist = $artist, SourceFormat = $fmt, TuningName = $tuning, DurationSec = $dur
                    WHERE Id = $id
                    """;
                upd.Parameters.AddWithValue("$id", existingId);
                upd.Parameters.AddWithValue("$title", song.Title);
                upd.Parameters.AddWithValue("$artist", song.Artist);
                upd.Parameters.AddWithValue("$fmt", song.SourceFormat);
                upd.Parameters.AddWithValue("$tuning", song.Tuning.Name);
                upd.Parameters.AddWithValue("$dur", song.DurationSec);
                upd.ExecuteNonQuery();
                return existingId;
            }
        }

        string id = string.IsNullOrWhiteSpace(song.Id) ? Guid.NewGuid().ToString("N") : song.Id;
        using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO Songs (Id, Title, Artist, SourcePath, SourceFormat, TuningName, DurationSec, AddedUtc)
            VALUES ($id, $title, $artist, $path, $fmt, $tuning, $dur, $added)
            """;
        ins.Parameters.AddWithValue("$id", id);
        ins.Parameters.AddWithValue("$title", song.Title);
        ins.Parameters.AddWithValue("$artist", song.Artist);
        ins.Parameters.AddWithValue("$path", fullPath);
        ins.Parameters.AddWithValue("$fmt", song.SourceFormat);
        ins.Parameters.AddWithValue("$tuning", song.Tuning.Name);
        ins.Parameters.AddWithValue("$dur", song.DurationSec);
        ins.Parameters.AddWithValue("$added", DateTime.UtcNow.ToString("O"));
        ins.ExecuteNonQuery();
        return id;
    }

    public void RecordResult(string songId, SessionResult result, string mode)
    {
        if (string.Equals(mode, "Demo", StringComparison.OrdinalIgnoreCase)) return;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO HighScores (SongId, Score, AccuracyPercent, MaxCombo, Stars, Mode, PlayedUtc)
            SELECT $songId, $score, $acc, $combo, $stars, $mode, $utc
            WHERE EXISTS (SELECT 1 FROM Songs WHERE Id = $songId)
            """;
        cmd.Parameters.AddWithValue("$songId", songId);
        cmd.Parameters.AddWithValue("$score", result.TotalScore);
        cmd.Parameters.AddWithValue("$acc", result.AccuracyPercent);
        cmd.Parameters.AddWithValue("$combo", result.MaxCombo);
        cmd.Parameters.AddWithValue("$stars", result.Stars);
        cmd.Parameters.AddWithValue("$mode", mode);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<LibrarySongEntry> GetAllSongs(string? searchFilter = null)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                s.Id, s.Title, s.Artist, s.SourcePath, s.SourceFormat, s.TuningName, s.DurationSec,
                CAST(ROUND(COALESCE(MAX(h.AccuracyPercent), 0.0) * 100) AS INTEGER) AS BestScore,
                COALESCE(MAX(h.AccuracyPercent), 0.0) AS BestAcc,
                COALESCE(MAX(h.Stars), 0) AS BestStars,
                COUNT(h.Id) > 0 AS HasRecord
            FROM Songs s
            LEFT JOIN HighScores h ON h.SongId = s.Id AND h.Mode COLLATE NOCASE <> 'Demo'
            WHERE ($q IS NULL OR s.Title LIKE $like OR s.Artist LIKE $like)
            GROUP BY s.Id
            ORDER BY s.Title ASC
            """;

        bool hasFilter = !string.IsNullOrWhiteSpace(searchFilter);
        cmd.Parameters.AddWithValue("$q", hasFilter ? searchFilter! : DBNull.Value);
        cmd.Parameters.AddWithValue("$like", hasFilter ? $"%{searchFilter!.Trim()}%" : DBNull.Value);

        var list = new List<LibrarySongEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LibrarySongEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetDouble(6),
                reader.GetInt32(7),
                reader.GetDouble(8),
                reader.GetInt32(9),
                reader.GetBoolean(10)));
        }

        return list;
    }

    public IReadOnlyList<HighScoreEntry> GetTopScores(string songId, int limit = 10)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, SongId, CAST(ROUND(AccuracyPercent * 100) AS INTEGER), AccuracyPercent, MaxCombo, Stars, Mode, PlayedUtc
            FROM HighScores
            WHERE SongId = $songId AND Mode COLLATE NOCASE <> 'Demo'
            ORDER BY AccuracyPercent DESC, MaxCombo DESC, PlayedUtc DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$songId", songId);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<HighScoreEntry>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new HighScoreEntry(
                r.GetInt64(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetDouble(3),
                r.GetInt32(4),
                r.GetInt32(5),
                r.GetString(6),
                r.GetString(7)));
        }

        return list;
    }

    public GuitarTonePreset GetPresetForSong(string songId, string fallbackPresetId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PresetId, CustomPresetJson FROM SongTonePresets WHERE SongId = $songId LIMIT 1";
        cmd.Parameters.AddWithValue("$songId", songId);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            string presetId = reader.GetString(0);
            if (!reader.IsDBNull(1))
            {
                string json = reader.GetString(1);
                try
                {
                    var custom = JsonSerializer.Deserialize<GuitarTonePreset>(json);
                    if (custom is not null)
                    {
                        return custom;
                    }
                }
                catch
                {
                    // Fall back to factory preset ID
                }
            }

            return TonePresetLibrary.FindById(presetId);
        }

        return TonePresetLibrary.FindById(fallbackPresetId);
    }

    public void SavePresetForSong(string songId, GuitarTonePreset preset, bool saveCustomParameters)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SongTonePresets (SongId, PresetId, CustomPresetJson, UpdatedUtc)
            VALUES ($songId, $presetId, $json, $utc)
            ON CONFLICT(SongId) DO UPDATE SET
                PresetId = excluded.PresetId,
                CustomPresetJson = excluded.CustomPresetJson,
                UpdatedUtc = excluded.UpdatedUtc
            """;
        cmd.Parameters.AddWithValue("$songId", songId);
        cmd.Parameters.AddWithValue("$presetId", preset.Id);
        cmd.Parameters.AddWithValue("$json", saveCustomParameters ? JsonSerializer.Serialize(preset) : DBNull.Value);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public bool RemoveSong(string songId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$songId", songId);
        cmd.CommandText = """
            INSERT OR IGNORE INTO RemovedSongs (SourcePath)
            SELECT SourcePath FROM Songs WHERE Id = $songId
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "DELETE FROM Songs WHERE Id = $songId";
        bool removed = cmd.ExecuteNonQuery() > 0;
        transaction.Commit();
        return removed;
    }

    private bool IsKnownPath(string fullPath)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM Songs WHERE SourcePath = $path
            UNION ALL
            SELECT 1 FROM RemovedSongs WHERE SourcePath = $path
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$path", fullPath);
        return cmd.ExecuteScalar() is not null;
    }
}
