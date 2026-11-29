ALTER TABLE AudioCache RENAME TO LegacyAudio;
ALTER TABLE PlaylistItems RENAME TO LegacyMembers;
ALTER TABLE Tracks RENAME TO LegacyTracks;
DROP INDEX IF EXISTS PlaylistItemsByTrack;

CREATE TABLE Tracks (
    Id INTEGER PRIMARY KEY,
    Bvid TEXT NOT NULL,
    Part INTEGER NOT NULL CHECK(Part > 0),
    Title TEXT NOT NULL,
    UNIQUE(Bvid, Part)
);
CREATE TABLE PlaylistItems (
    PlaylistId TEXT NOT NULL REFERENCES Playlists(Id) ON DELETE CASCADE,
    TrackId INTEGER NOT NULL REFERENCES Tracks(Id) ON DELETE CASCADE,
    Position INTEGER NOT NULL,
    PRIMARY KEY(PlaylistId,TrackId),
    UNIQUE(PlaylistId,Position)
);
CREATE INDEX PlaylistItemsByTrack ON PlaylistItems(TrackId);
CREATE TABLE PlayHistory (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    TrackId INTEGER NOT NULL REFERENCES Tracks(Id),
    Title TEXT NOT NULL,
    StartedAt INTEGER NOT NULL
);
CREATE INDEX PlayHistoryByTrack ON PlayHistory(TrackId);
CREATE TABLE AudioCache (
    FileId TEXT PRIMARY KEY NOT NULL,
    Bvid TEXT NOT NULL,
    Cid INTEGER NOT NULL CHECK(Cid>0),
    Quality INTEGER NOT NULL,
    Codec TEXT NOT NULL,
    Bitrate INTEGER NOT NULL,
    UNIQUE(Bvid,Cid,Quality)
);
CREATE TABLE AccountAudio (
    AccountUid INTEGER NOT NULL REFERENCES Accounts(Uid),
    TrackId INTEGER NOT NULL REFERENCES Tracks(Id),
    FileId TEXT NOT NULL REFERENCES AudioCache(FileId) ON DELETE CASCADE,
    PRIMARY KEY(AccountUid,TrackId,FileId)
);
CREATE INDEX AccountAudioByFile ON AccountAudio(FileId);
CREATE TABLE TemporaryTracks (
    TrackId INTEGER PRIMARY KEY REFERENCES Tracks(Id) ON DELETE CASCADE,
    LastUsed INTEGER NOT NULL
);

-- All previous releases admitted the first part only, even if its CID later changed.
INSERT INTO Tracks(Id,Bvid,Part,Title)
SELECT Id,Bvid,1,Title FROM LegacyTracks WHERE Id IN (SELECT MIN(Id) FROM LegacyTracks GROUP BY Bvid);
INSERT INTO PlaylistItems(PlaylistId,TrackId,Position)
SELECT m.PlaylistId,t.Id,MIN(m.Position)
FROM LegacyMembers m JOIN LegacyTracks old ON old.Id=m.TrackId JOIN Tracks t ON t.Bvid=old.Bvid
GROUP BY m.PlaylistId,t.Id;
INSERT INTO AudioCache(FileId,Bvid,Cid,Quality,Codec,Bitrate)
SELECT a.FileId,t.Bvid,t.Cid,a.Quality,a.Codec,a.Bitrate
FROM LegacyAudio a JOIN LegacyTracks t ON t.Id=a.TrackId
WHERE a.OfflineAllowed=1 AND a.rowid IN (
    SELECT MIN(b.rowid) FROM LegacyAudio b JOIN LegacyTracks s ON b.TrackId=s.Id
    WHERE b.OfflineAllowed=1 GROUP BY s.Bvid,s.Cid,b.Quality
);
INSERT OR IGNORE INTO AccountAudio(AccountUid,TrackId,FileId)
SELECT a.AccountUid,t.Id,f.FileId FROM LegacyAudio a JOIN LegacyTracks old ON old.Id=a.TrackId
JOIN Tracks t ON t.Bvid=old.Bvid JOIN AudioCache f ON f.Bvid=old.Bvid AND f.Cid=old.Cid AND f.Quality=a.Quality
WHERE a.OfflineAllowed=1;
DROP TABLE LegacyAudio;
DROP TABLE LegacyMembers;
DROP TABLE LegacyTracks;
PRAGMA user_version=2;
