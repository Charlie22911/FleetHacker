using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaReviewer
{
    public static partial class Catalog
    {
        public const int ApplicationId = 0x4D435257;
        public const int SchemaVersion = 17;
        internal static string Now()
        {
            return DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        }

        public static void Initialize(SqliteConnection db, bool create)
        {
            Initialize(db, create, CancellationToken.None, null);
        }

        internal static void Initialize(SqliteConnection db, bool create, CancellationToken token, Action<OperationProgress> progress)
        {
            if (create)
            {
                if (Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table'")) != 0)
                    throw new InvalidDataException("Create requires an empty new database; an existing database is never overwritten.");
                db.Script("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; BEGIN IMMEDIATE;");
                try
                {
                    db.Script(Schema + Migrations.Schema2 + Migrations.Schema3 + Migrations.Schema4 + Migrations.Schema5 + Migrations.Schema6 + Migrations.Schema7 + Migrations.Schema8 + Migrations.Schema9 + Migrations.Schema10 + Migrations.Schema11 + Migrations.Schema12 + Migrations.Schema13 + Migrations.Schema14 + Migrations.Schema15 + Migrations.Schema16 + (FilePropertiesData.Schema + HistoricalEvidence.Schema) + " PRAGMA application_id=" + ApplicationId + "; PRAGMA user_version=" + SchemaVersion + ";");
                    db.Execute("INSERT INTO app_info(key,value) VALUES('workspace_id',?)", Guid.NewGuid().ToString());
                    db.Execute("INSERT INTO app_info(key,value) VALUES('revision','0')");
                    db.Execute("COMMIT");
                }
                catch
                {
                    Rollback(db);
                    throw;
                }
            }
            else
            {
                long id = Convert.ToInt64(db.Scalar("PRAGMA application_id")), version = Convert.ToInt64(db.Scalar("PRAGMA user_version"));
                if (id != ApplicationId)
                    throw new InvalidDataException("This is not a native reviewer database. Use explicit Import HTML for an HTML database.");
                if (version < 1 || version > SchemaVersion)
                    throw new InvalidDataException("Unsupported native schema version " + version + "; no migration or overwrite was attempted.");
                if (HasIncompleteImport(db))
                    throw new InvalidDataException("This import is incomplete and cannot be opened for review. The HTML original remains intact.");
                Migrations.Apply(db, SchemaVersion, token, progress);
                db.Script("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            }

            db.Script("PRAGMA cache_size=-32768; PRAGMA mmap_size=0; PRAGMA wal_autocheckpoint=1000; PRAGMA journal_size_limit=33554432; CREATE INDEX IF NOT EXISTS scans_started ON scans(id,started_at); CREATE INDEX IF NOT EXISTS original_links_group ON original_links(group_id,capture_id); CREATE INDEX IF NOT EXISTS resolved_locations_run_occ ON resolved_locations(run_id,occurrence_id); CREATE INDEX IF NOT EXISTS identity_runs_state ON identity_runs(id,state); CREATE INDEX IF NOT EXISTS review_groups_reviewer ON review_groups(status,retired,reviewer COLLATE NOCASE);");
        }

        static bool HasIncompleteImport(SqliteConnection db)
        {
            object value = db.Scalar("SELECT value FROM app_info WHERE key='import_state'");
            return value != null && (string)value != "complete";
        }

        internal const string Schema = @"
CREATE TABLE app_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE roots(id TEXT PRIMARY KEY,path TEXT NOT NULL,path_key TEXT NOT NULL UNIQUE,label TEXT NOT NULL,legacy_json TEXT);
CREATE TABLE scans(id TEXT PRIMARY KEY,root_id TEXT NOT NULL REFERENCES roots(id),state TEXT NOT NULL,started_at TEXT NOT NULL,completed_at TEXT,config_json TEXT NOT NULL,current_user INTEGER NOT NULL DEFAULT 0,manifest_complete INTEGER NOT NULL DEFAULT 0,legacy_json TEXT);
CREATE TABLE scan_users(scan_id TEXT NOT NULL REFERENCES scans(id),ordinal INTEGER,name TEXT NOT NULL,path TEXT NOT NULL,path_key TEXT NOT NULL,sort_key TEXT NOT NULL,state TEXT NOT NULL,root_files INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(scan_id,path_key),UNIQUE(scan_id,ordinal));
CREATE INDEX user_unordered ON scan_users(scan_id,root_files DESC,sort_key,path) WHERE ordinal IS NULL;
CREATE TABLE jobs(id INTEGER PRIMARY KEY AUTOINCREMENT,scan_id TEXT NOT NULL REFERENCES scans(id),user_ordinal INTEGER NOT NULL,kind TEXT NOT NULL,path TEXT NOT NULL,path_key TEXT NOT NULL,state TEXT NOT NULL,signature TEXT,attempts INTEGER NOT NULL DEFAULT 0,error TEXT,occurrence_id TEXT,legacy_seq INTEGER,UNIQUE(scan_id,kind,path_key));
CREATE INDEX jobs_pending ON jobs(scan_id,user_ordinal,state,kind,id);
CREATE UNIQUE INDEX jobs_preview_content ON jobs(scan_id,signature) WHERE kind='preview';
CREATE TABLE scan_counters(scan_id TEXT NOT NULL,kind TEXT NOT NULL,state TEXT NOT NULL,total INTEGER NOT NULL,PRIMARY KEY(scan_id,kind,state));
CREATE TRIGGER job_added AFTER INSERT ON jobs BEGIN INSERT INTO scan_counters VALUES(NEW.scan_id,NEW.kind,NEW.state,1) ON CONFLICT(scan_id,kind,state) DO UPDATE SET total=total+1; END;
CREATE TRIGGER job_moved AFTER UPDATE OF state ON jobs WHEN OLD.state<>NEW.state BEGIN UPDATE scan_counters SET total=total-1 WHERE scan_id=OLD.scan_id AND kind=OLD.kind AND state=OLD.state; INSERT INTO scan_counters VALUES(NEW.scan_id,NEW.kind,NEW.state,1) ON CONFLICT(scan_id,kind,state) DO UPDATE SET total=total+1; END;
CREATE TRIGGER job_removed AFTER DELETE ON jobs BEGIN UPDATE scan_counters SET total=total-1 WHERE scan_id=OLD.scan_id AND kind=OLD.kind AND state=OLD.state; END;
CREATE TABLE contents(id INTEGER PRIMARY KEY AUTOINCREMENT,algorithm TEXT NOT NULL,algorithm_version INTEGER NOT NULL,size INTEGER NOT NULL,digest TEXT NOT NULL,sampling TEXT NOT NULL DEFAULT '',legacy_hash TEXT NOT NULL,first_seen TEXT NOT NULL,last_seen TEXT NOT NULL,legacy_json TEXT,UNIQUE(algorithm,algorithm_version,size,digest,sampling));
CREATE INDEX content_legacy_hash ON contents(legacy_hash);
CREATE TABLE review_groups(id INTEGER PRIMARY KEY AUTOINCREMENT,root_id TEXT NOT NULL REFERENCES roots(id),content_id INTEGER NOT NULL REFERENCES contents(id),display_sequence INTEGER UNIQUE,status TEXT NOT NULL CHECK(status IN('TO_REVIEW','COMPLIANT','NON_COMPLIANT','EVIDENCE')),reviewer TEXT NOT NULL DEFAULT '',notes TEXT NOT NULL DEFAULT '',reviewed_at TEXT,legacy_key TEXT NOT NULL UNIQUE,legacy_json TEXT,UNIQUE(root_id,content_id));
CREATE INDEX review_bucket_sequence ON review_groups(status,display_sequence);
CREATE TABLE bucket_totals(status TEXT PRIMARY KEY,total INTEGER NOT NULL);
INSERT INTO bucket_totals VALUES('TO_REVIEW',0),('COMPLIANT',0),('NON_COMPLIANT',0),('EVIDENCE',0);
CREATE TRIGGER group_added AFTER INSERT ON review_groups BEGIN UPDATE bucket_totals SET total=total+1 WHERE status=NEW.status; END;
CREATE TRIGGER group_moved AFTER UPDATE OF status ON review_groups WHEN OLD.status<>NEW.status BEGIN UPDATE bucket_totals SET total=total-1 WHERE status=OLD.status; UPDATE bucket_totals SET total=total+1 WHERE status=NEW.status; END;
CREATE TRIGGER group_removed AFTER DELETE ON review_groups BEGIN UPDATE bucket_totals SET total=total-1 WHERE status=OLD.status; END;
CREATE TABLE occurrences(id TEXT PRIMARY KEY,root_id TEXT NOT NULL REFERENCES roots(id),content_id INTEGER NOT NULL REFERENCES contents(id),path TEXT NOT NULL,path_key TEXT NOT NULL,name TEXT NOT NULL,extension TEXT NOT NULL,user_folder TEXT NOT NULL,size INTEGER NOT NULL,modified_ticks INTEGER NOT NULL,file_identity TEXT,last_scan_id TEXT,superseded INTEGER NOT NULL DEFAULT 0,legacy_json TEXT,UNIQUE(root_id,path_key,content_id));
CREATE INDEX occurrence_active_path ON occurrences(root_id,path_key,superseded);
CREATE INDEX occurrence_content ON occurrences(root_id,content_id,superseded);
CREATE INDEX occurrence_filter ON occurrences(root_id,user_folder,extension,superseded);
CREATE TABLE previews(content_id INTEGER PRIMARY KEY REFERENCES contents(id),state TEXT NOT NULL,mime TEXT,width INTEGER,height INTEGER,bytes BLOB,error TEXT,decoder TEXT);
CREATE TABLE operations(id TEXT PRIMARY KEY,payload_hash TEXT NOT NULL,committed_at TEXT NOT NULL,revision INTEGER NOT NULL);
CREATE TABLE review_events(id TEXT PRIMARY KEY,group_id INTEGER REFERENCES review_groups(id),decision_key TEXT NOT NULL,previous_status TEXT,new_status TEXT,at TEXT,reviewer TEXT,notes TEXT,bulk_id TEXT);
CREATE INDEX review_history ON review_events(group_id,at);
CREATE TABLE diagnostics(id INTEGER PRIMARY KEY AUTOINCREMENT,at TEXT NOT NULL,level TEXT NOT NULL,stage TEXT NOT NULL,path TEXT,message TEXT NOT NULL);
CREATE TABLE import_extensions(kind TEXT NOT NULL,id TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(kind,id));
CREATE TABLE evidence_vault(id INTEGER PRIMARY KEY CHECK(id=1),salt BLOB NOT NULL,iterations INTEGER NOT NULL,check_iv BLOB NOT NULL,check_ciphertext BLOB NOT NULL,created_at TEXT NOT NULL);
CREATE TABLE evidence_items(decision_key TEXT PRIMARY KEY,hash TEXT NOT NULL,iv BLOB NOT NULL,ciphertext BLOB NOT NULL,captured_at TEXT NOT NULL,ciphertext_size INTEGER NOT NULL);
CREATE TABLE evidence_manifests(decision_key TEXT PRIMARY KEY,hash TEXT NOT NULL,metadata_iv BLOB NOT NULL,metadata_ciphertext BLOB NOT NULL,preview_iv BLOB,preview_ciphertext BLOB,preview_mime TEXT,preview_width INTEGER,preview_height INTEGER,captured_at TEXT NOT NULL,original_size INTEGER NOT NULL,chunk_size INTEGER NOT NULL,chunk_count INTEGER NOT NULL,ciphertext_size INTEGER NOT NULL,version INTEGER NOT NULL);
CREATE TABLE evidence_chunks(decision_key TEXT NOT NULL,chunk_index INTEGER NOT NULL,iv BLOB NOT NULL,ciphertext BLOB NOT NULL,PRIMARY KEY(decision_key,chunk_index));
";
        public static string Root(SqliteConnection db, string path)
        {
            string friendly = Paths.Source(path), key = Paths.Key(friendly);
            object id = db.Scalar("SELECT s.id FROM source_roots s JOIN roots r ON r.id=s.id WHERE s.path_key=? ORDER BY CASE WHEN r.path_key=? THEN 0 ELSE 1 END,r.id COLLATE BINARY LIMIT 1", key, key);
            if (id != null)
                return (string)id;
            if (db.Scalar("SELECT 1 FROM roots WHERE path_key=?", key) != null)
                throw new InvalidOperationException("This recorded source is connected elsewhere. Use its current source path for a new scan.");
            string value = Guid.NewGuid().ToString();
            db.Execute("INSERT INTO roots(id,path,path_key,label) VALUES(?,?,?,?)", value, friendly, key, Path.GetFileName(friendly));
            return value;
        }

        internal static long Revision(SqliteConnection db)
        {
            return Convert.ToInt64(db.Scalar("SELECT value FROM app_info WHERE key='revision'"), CultureInfo.InvariantCulture);
        }

        internal static long Bump(SqliteConnection db)
        {
            db.Execute("UPDATE app_info SET value=CAST(value AS INTEGER)+1 WHERE key='revision'");
            return Revision(db);
        }

        public static long Publish(SqliteConnection db, FileRecord item)
        {
            db.Execute("BEGIN IMMEDIATE");
            try
            {
                long id = PublishRaw(db, item);
                Bump(db);
                db.Execute("COMMIT");
                return id;
            }
            catch
            {
                Rollback(db);
                throw;
            }
        }

        internal static void PublishBatch(SqliteConnection db, List<FileRecord> items)
        {
            db.Execute("BEGIN IMMEDIATE");
            try
            {
                foreach (FileRecord item in items)
                    PublishRaw(db, item);
                Bump(db);
                db.Execute("COMMIT");
            }
            catch
            {
                Rollback(db);
                throw;
            }
        }

        internal static long PublishRaw(SqliteConnection db, FileRecord item)
        {
            bool sampled = item.Algorithm == "sampled-sha256-v1";
            string digest = sampled && item.Hash != null && item.Hash.StartsWith("q2:", StringComparison.Ordinal) ? item.Hash.Substring(3) : item.Hash;
            if (item.Size < 0 || digest == null || digest.Length != 64 || digest.Any(c => !Uri.IsHexDigit(c)) || (sampled && !item.Hash.StartsWith("q2:", StringComparison.Ordinal)) || item.AlgorithmVersion != 1 || (!sampled && item.Algorithm != "sha256") || item.Sampling == null || item.Sampling.Length > 256 || (sampled ? item.Sampling.Length == 0 : item.Sampling.Length != 0))
                throw new InvalidDataException("Invalid completed fingerprint");
            string hash = item.Hash.ToLowerInvariant(), now = Now(), relative = item.RelativePath.Replace('/', '\\'), key = Paths.Key(relative);
            digest = digest.ToLowerInvariant();
            object existing = db.Scalar("SELECT id FROM contents WHERE algorithm=? AND algorithm_version=? AND size=? AND digest=? AND sampling=?", item.Algorithm, item.AlgorithmVersion, item.Size, digest, item.Sampling);
            // The final HTML q2 method has these fixed parameters. Preserve its keys and ciphertext aliases.
            if (existing == null && sampled && item.Sampling == new FingerprintPolicy().Parameters)
                existing = db.Scalar("SELECT id FROM contents WHERE algorithm='sampled-sha256-v1' AND algorithm_version=1 AND size=? AND digest=? AND sampling=? AND legacy_hash=?", item.Size, digest, "html-v4:" + hash, hash);
            if (existing == null)
            {
                db.Execute("INSERT INTO contents(algorithm,algorithm_version,size,digest,sampling,legacy_hash,first_seen,last_seen) VALUES(?,?,?,?,?,?,?,?)", item.Algorithm, item.AlgorithmVersion, item.Size, digest, item.Sampling, hash, now, now);
                existing = db.LastId;
            }

            long content = Convert.ToInt64(existing);
            db.Execute("UPDATE contents SET last_seen=? WHERE id=?", now, content);
            string identity = hash + (sampled ? "|" + item.Size.ToString(CultureInfo.InvariantCulture) + "|" + item.Sampling : "");
            string legacyKey = item.RootId + "|" + identity;
            object savedGroup = db.Scalar("SELECT id FROM review_groups WHERE root_id=? AND content_id=? AND retired=0", item.RootId, content);
            object redirected = db.Scalar("SELECT source_group FROM review_group_redirects WHERE root_id=? AND content_id=?", item.RootId, content);
            if (savedGroup == null && redirected != null)
                savedGroup = redirected;
            if (savedGroup == null)
            {
                if (db.Scalar("SELECT 1 FROM review_groups WHERE legacy_key=?", legacyKey) != null)
                    legacyKey = item.RootId + "|native:" + Guid.NewGuid().ToString("N");
                db.Execute("INSERT INTO review_groups(root_id,content_id,status,legacy_key) VALUES(?,?,'TO_REVIEW',?)", item.RootId, content, legacyKey);
                savedGroup = db.LastId;
            }

            long group = Convert.ToInt64(savedGroup);
            db.Execute("UPDATE review_groups SET display_sequence=id WHERE id=? AND display_sequence IS NULL", group);
            if (item.ScanId != null && !sampled && !item.ReviewConflict)
                group = ReuseReviewed(db, group, content, item.RootId, relative);
            else if (redirected != null)
                group = Convert.ToInt64(db.Scalar("SELECT target_group FROM review_group_redirects WHERE source_group=?", redirected));
            string occurrence = item.RootId + "|" + relative.Replace('\\', '/') + "|" + identity;
            object resolved = db.Scalar("SELECT o.id FROM group_occurrences o WHERE o.root_id=? AND o.path_key=? AND o.content_id=? ORDER BY o.superseded,o.modified_ticks DESC,o.occurrence_order LIMIT 1", item.RootId, key, content);
            db.Execute("UPDATE occurrences SET superseded=1 WHERE id IN(SELECT o.id FROM group_occurrences o WHERE o.root_id=? AND o.path_key=? AND o.content_id<>? AND o.superseded=0)", item.RootId, key, content);
            string folderPath = Archives.IsPath(relative) ? Archives.Split(relative)[0] : relative;
            string folder = folderPath.IndexOf('\\') < 0 ? "" : folderPath.Substring(0, folderPath.IndexOf('\\'));
            if (resolved != null)
            {
                occurrence = (string)resolved;
                db.Execute("UPDATE occurrences SET size=?,modified_ticks=?,file_identity=?,last_scan_id=?,superseded=0 WHERE id=?", item.Size, item.ModifiedTicks, item.FileIdentity, item.ScanId, occurrence);
            }
            else
            {
                db.Execute("INSERT INTO occurrences(id,root_id,content_id,path,path_key,name,extension,user_folder,size,modified_ticks,file_identity,last_scan_id) VALUES(?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(root_id,path_key,content_id) DO UPDATE SET extension=excluded.extension,size=excluded.size,modified_ticks=excluded.modified_ticks,file_identity=excluded.file_identity,last_scan_id=excluded.last_scan_id,superseded=0", occurrence, item.RootId, content, relative, key, item.Name, item.Extension, folder, item.Size, item.ModifiedTicks, item.FileIdentity, item.ScanId);
                occurrence = (string)db.Scalar("SELECT id FROM occurrences WHERE root_id=? AND path_key=? AND content_id=?", item.RootId, key, content);
            }

            if (Archives.IsPath(relative))
            {
                var parts = Archives.Split(relative);
                var member = Archives.Parse(item.FileIdentity, parts[1]);
                db.Execute("INSERT INTO archive_locations VALUES(?,?,?,?,?,?,?) ON CONFLICT(occurrence_id) DO UPDATE SET member_offset=excluded.member_offset,compressed_size=excluded.compressed_size,crc32=excluded.crc32,method=excluded.method", occurrence, parts[0], parts[1], member.Offset, member.Compressed, (long)member.Crc, (int)member.Method);
            }

            FilePropertiesData.Store(db, occurrence, item.Properties);
            if (item.ScanId != null && !sampled && !item.ReviewConflict)
                RetireReplacedCandidates(db, group, item.RootId, key, content, item.VerifiedCopySampleHash);
            if (item.ScanId != null)
            {
                object binding = db.Scalar("SELECT connection_id FROM root_source_heads WHERE root_id=?", item.RootId);
                if (binding != null)
                    db.Execute("INSERT INTO source_observations VALUES(?,?,?,?,?) ON CONFLICT(occurrence_id) DO UPDATE SET connection_id=excluded.connection_id,size=excluded.size,modified_ticks=excluded.modified_ticks,file_identity=excluded.file_identity", occurrence, binding, item.Size, item.ModifiedTicks, item.FileIdentity);
            }

            if (item.JobId != 0)
            {
                db.Execute("UPDATE jobs SET state='complete',occurrence_id=?,signature=?,error=NULL WHERE id=?", occurrence, item.Size.ToString(CultureInfo.InvariantCulture) + ":" + ((item.ModifiedTicks - 621355968000000000L) / 10000).ToString(CultureInfo.InvariantCulture), item.JobId);
                if (db.Scalar("SELECT 1 FROM previews WHERE content_id=? AND state='available'", content) == null)
                    db.Execute("INSERT OR IGNORE INTO jobs(scan_id,user_ordinal,kind,path,path_key,state,signature,occurrence_id) VALUES(?,?,'preview',?,?,'pending',?,?)", item.ScanId, item.UserOrdinal, relative, key, content.ToString(CultureInfo.InvariantCulture), occurrence);
            }

            return group;
        }

        internal static void Rollback(SqliteConnection db)
        {
            try
            {
                db.ConfirmRollback();
            }
            catch (Exception error)
            {
                throw new UncertainDatabaseStateException(error);
            }
        }

        internal static long[] Totals(SqliteConnection db)
        {
            var totals = new long[4];
            string[] names =
            {
                "TO_REVIEW",
                "COMPLIANT",
                "NON_COMPLIANT",
                "EVIDENCE"
            };
            foreach (object[] row in db.Query("SELECT status,total FROM bucket_totals", new object[0], 4))
            {
                int i = Array.IndexOf(names, (string)row[0]);
                if (i >= 0)
                    totals[i] = (long)row[1];
            }

            return totals;
        }

        internal static Dictionary<long, long> Review(SqliteConnection db, ReviewRequest r)
        {
            if (String.IsNullOrEmpty(r.OperationId) || r.OperationId.Length > 100 || r.GroupIds == null || r.GroupIds.Length == 0 || r.GroupIds.Length > 200 || !new[]
            {
                "TO_REVIEW",
                "COMPLIANT",
                "NON_COMPLIANT"
            }.Contains(r.Status) || r.Notes.Length > 16384 || r.Reviewer.Length > 128)
                throw new ArgumentException("Invalid bounded review action; Evidence requires verified capture.");
            long[] ids = r.GroupIds.Distinct().OrderBy(x => x).ToArray();
            string payload = r.Status + "\n" + r.Reviewer.Length + ":" + r.Reviewer + "\n" + r.Notes.Length + ":" + r.Notes + "\n" + String.Join(",", ids.Select(x => x.ToString(CultureInfo.InvariantCulture)));
            string digest;
            using (var sha = SHA256.Create())
                digest = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(payload))).Replace("-", "").ToLowerInvariant();
            var revisions = new Dictionary<long, long>(ids.Length);
            db.Execute("BEGIN IMMEDIATE");
            try
            {
                object existing = db.Scalar("SELECT payload_hash FROM operations WHERE id=?", r.OperationId);
                if (existing != null)
                {
                    if ((string)existing != digest)
                        throw new InvalidOperationException("Operation identifier has a different payload; it cannot be replayed.");
                    db.Execute("COMMIT");
                    return null;
                }

                foreach (long id in ids)
                {
                    var rows = db.Query("SELECT status,legacy_key,review_revision FROM review_groups WHERE id=? AND retired=0", new object[] { id }, 1);
                    if (rows.Count == 0)
                        throw new InvalidOperationException("A selected review group no longer exists; selection is retained.");
                    long expected;
                    if (r.ExpectedRevisions != null && (!r.ExpectedRevisions.TryGetValue(id, out expected) || expected != (long)rows[0][2]))
                        throw new InvalidOperationException("The inspected review changed. Reload its current review before saving; your draft was retained.");
                    if ((string)rows[0][0] == "EVIDENCE")
                        throw new InvalidOperationException("Unlock Supervisor access and reclassify this item from Evidence.");
                    bool extended = HasExtendedReviewText(db, id);
                    bool keepNotes = r.Notes.Length == 0 && db.Scalar("SELECT 1 FROM stego_flags sf JOIN review_groups g ON g.id=sf.group_id AND g.content_id=sf.content_id WHERE g.id=?", id) != null;
                    string reviewNotes = keepNotes ? (string)db.Scalar("SELECT substr(notes,1,16384) FROM review_groups WHERE id=?", id) : StegoFindings.ReviewNotes(db, id, r.Notes);
                    if (keepNotes)
                        db.Execute("UPDATE review_groups SET status=?,reviewer=?,reviewed_at=? WHERE id=?", r.Status, r.Reviewer, Now(), id);
                    else
                        db.Execute("UPDATE review_groups SET status=?,reviewer=?,notes=?,reviewed_at=? WHERE id=?", r.Status, r.Reviewer, reviewNotes, Now(), id);
                    db.Execute("UPDATE stego_flags SET review_operation=? WHERE group_id=? AND review_operation=''", r.OperationId, id);
                    if (!extended)
                        revisions.Add(id, ReviewRevision(db, id));
                    if (!keepNotes)
                        ImportedFields.Delete(db, "review_groups", id, "notes");
                    ImportedFields.Delete(db, "review_groups", id, "reviewer");
                    db.Execute("INSERT INTO review_events VALUES(?,?,?,?,?,?,?,?,?)", Guid.NewGuid().ToString(), id, rows[0][1], rows[0][0], r.Status, Now(), r.Reviewer, reviewNotes, r.OperationId);
                }

                long revision = Bump(db);
                db.Execute("INSERT INTO operations VALUES(?,?,?,?)", r.OperationId, digest, Now(), revision);
                db.Execute("COMMIT");
                return revisions;
            }
            catch
            {
                Rollback(db);
                throw;
            }
        }

        internal static void Log(SqliteConnection db, string level, string stage, string path, string message)
        {
            db.Execute("INSERT INTO diagnostics(at,level,stage,path,message) VALUES(?,?,?,?,?)", Now(), level, stage, path, message.Length > 4096 ? message.Substring(0, 4096) : message);
            db.Execute("DELETE FROM diagnostics WHERE id<(SELECT COALESCE(MAX(id),0)-499 FROM diagnostics)");
        }
    }

}
