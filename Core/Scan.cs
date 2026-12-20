using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace MediaReviewer
{
    internal sealed class ScanJob
    {
        internal long Id;
        internal int User;
        internal string Path, Kind, Signature, Occurrence;
        internal bool RequiresFull;
    }

    internal sealed class DiscoveryRow
    {
        internal string Path, Kind, State, Signature;
        internal long Cost
        {
            get
            {
                return Path.Length * 2 + 2048;
            }
        }
    }

    internal sealed partial class ScanRunner
    {
        readonly ReviewerEngine engine;
        readonly string id;
        readonly bool resume;
        readonly int resumeWorkers;
        readonly Thread coordinator;
        readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        readonly BoundedQueue<FileRecord> prepared = new BoundedQueue<FileRecord>(32, 4 * 1024 * 1024);
        readonly List<Thread> fileWorkers = new List<Thread>();
        Thread publisher, decoder;
        readonly object reviewMatchGate = new object ();
        ScanOptions options;
        string rootId;
        int currentUser = -1, activeHash;
        volatile bool finished;
        volatile string workerFailure;
        internal bool Finished
        {
            get
            {
                return finished;
            }
        }

        internal ScanRunner(ReviewerEngine owner, ScanOptions config, string scanId, bool continuing, int workers)
        {
            engine = owner;
            options = config;
            id = scanId;
            resume = continuing;
            resumeWorkers = workers;
            coordinator = new Thread(Run)
            {
                IsBackground = true,
                Name = "MediaReviewer discovery"
            };
        }

        internal void Start()
        {
            coordinator.Start();
        }

        internal void Cancel()
        {
            cancellation.Cancel();
            engine.Update(s =>
            {
                s.CancelRequested = true;
                s.Stage = "Cancellation requested; waiting for owned workers";
            });
        }

        internal void Join()
        {
            if (Thread.CurrentThread != coordinator)
                coordinator.Join();
        }

        object Write(Func<SqliteConnection, object> body, long bytes = 1024)
        {
            return engine.WaitWrite(body, bytes);
        }

        string Full(string relative)
        {
            return String.IsNullOrEmpty(relative) ? options.RootPath : Catalog.PreviewSourcePath(options.RootPath, relative);
        }

        void Run()
        {
            bool completed = false, withErrors = false, manifestStarted = false;
            string failure = null;
            string completionSummary = null;
            try
            {
                if (resume)
                {
                    object[] row = (object[])Write(db =>
                    {
                        var rows = db.Query(@"SELECT s.config_json,s.root_id,s.manifest_complete,s.state,r.path,
 COALESCE(h.connection_id,''),CASE WHEN c.applied_at>s.started_at THEN 1 ELSE 0 END
 FROM scans s JOIN source_roots r ON r.id=s.root_id
 LEFT JOIN root_source_heads h ON h.root_id=s.root_id LEFT JOIN source_connections c ON c.id=h.connection_id
 WHERE s.id=?", new object[] { id }, 1);
                        if (rows.Count == 0)
                            throw new InvalidDataException("Saved scan does not exist");
                        return rows[0];
                    });
                    if ((string)row[3] == "complete" || (string)row[3] == "complete_errors")
                        throw new InvalidOperationException("This scan is already complete. Start a fresh scan for additions.");
                    options = ScanOptions.FromJson((string)row[0]);
                    options.WorkerCount = resumeWorkers;
                    rootId = (string)row[1];
                    string currentPath = (string)row[4];
                    string currentIdentity = Paths.ScanRootIdentity(currentPath);
                    bool samePath = !String.IsNullOrEmpty(options.RootPath) && Paths.Key(Paths.Source(options.RootPath)) == Paths.Key(currentPath);
                    bool sameBinding = options.ManifestSourceHead == null ? (long)row[6] == 0 : options.ManifestSourceHead == (string)row[5];
                    bool sameRoot = options.ManifestRootIdentity != null ? options.ManifestRootIdentity == currentIdentity : samePath && sameBinding;
                    if (!sameRoot)
                        throw new InvalidOperationException("The saved manifest's source folder cannot be verified at its current location. Restore the original source or start a fresh scan. Saved reviews and checkpoints are preserved.");
                    options.RootPath = currentPath;
                    options.Validate();
                    Write(db =>
                    {
                        db.Execute("UPDATE jobs SET state='pending' WHERE scan_id=? AND state='processing'", id);
                        db.Execute("UPDATE scans SET state='running',config_json=? WHERE id=?", new JavaScriptSerializer().Serialize(options), id);
                        return null;
                    });
                    manifestStarted = true;
                    if ((long)row[2] == 0)
                        Manifest();
                }
                else
                {
                    options.Validate();
                    options.ManifestRootIdentity = Paths.ScanRootIdentity(options.RootPath);
                    rootId = (string)Write(db =>
                    {
                        string root = Catalog.Root(db, options.RootPath);
                        options.ManifestSourceHead = (string)db.Scalar("SELECT connection_id FROM root_source_heads WHERE root_id=?", root) ?? "";
                        string json = new JavaScriptSerializer().Serialize(options);
                        db.Execute("INSERT INTO scans(id,root_id,state,started_at,config_json) VALUES(?,?,'manifest',?,?)", id, root, Catalog.Now(), json);
                        return root;
                    });
                    manifestStarted = true;
                    Manifest();
                }

                int total = Convert.ToInt32(Write(db => db.Scalar("SELECT COUNT(*) FROM scan_users WHERE scan_id=?", id)));
                int done = Convert.ToInt32(Write(db => db.Scalar("SELECT COUNT(*) FROM scan_users WHERE scan_id=? AND state IN('complete','complete_errors','skipped')", id)));
                engine.Update(s =>
                {
                    s.TotalUsers = total;
                    s.CompletedUsers = done;
                    s.ResumeId = id;
                });
                StartWorkers();
                while (true)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    object[] user = (object[])Write(db =>
                    {
                        var users = db.Query("SELECT ordinal,name,path,root_files FROM scan_users WHERE scan_id=? AND state NOT IN('complete','complete_errors','skipped') ORDER BY ordinal LIMIT 1", new object[] { id }, 1);
                        return users.Count == 0 ? null : users[0];
                    });
                    if (user == null)
                        break;
                    int ordinal = Convert.ToInt32(user[0]);
                    Volatile.Write(ref currentUser, ordinal);
                    engine.Update(s =>
                    {
                        s.User = (string)user[1];
                        s.Stage = "Discovering and fingerprinting " + s.User;
                    });
                    Write(db =>
                    {
                        db.Execute("UPDATE scan_users SET state='running' WHERE scan_id=? AND ordinal=?", id, ordinal);
                        db.Execute("UPDATE scans SET current_user=? WHERE id=?", ordinal, id);
                        return null;
                    });
                    while (true)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        ScanJob directory = Claim("directory", ordinal);
                        if (directory != null)
                        {
                            Discover(directory, Convert.ToInt64(user[3]) != 0);
                            continue;
                        }

                        ScanJob archive = Claim("archive", ordinal);
                        if (archive != null)
                        {
                            DiscoverArchive(archive);
                            continue;
                        }

                        long pending = Convert.ToInt64(Write(db => db.Scalar("SELECT COUNT(*) FROM jobs WHERE scan_id=? AND user_ordinal=? AND state IN('pending','processing')", id, ordinal)));
                        Refresh();
                        if (pending == 0)
                            break;
                        if (cancellation.Token.WaitHandle.WaitOne(50))
                            cancellation.Token.ThrowIfCancellationRequested();
                    }

                    bool errors = Convert.ToInt64(Write(db => db.Scalar("SELECT COUNT(*) FROM jobs WHERE scan_id=? AND user_ordinal=? AND state='failed'", id, ordinal))) > 0;
                    Write(db =>
                    {
                        db.Execute("UPDATE scan_users SET state=? WHERE scan_id=? AND ordinal=?", errors ? "complete_errors" : "complete", id, ordinal);
                        return null;
                    });
                    withErrors |= errors;
                    done++;
                    engine.Update(s => s.CompletedUsers = done);
                }

                withErrors = Convert.ToInt64(Write(db => db.Scalar("SELECT COUNT(*) FROM jobs WHERE scan_id=? AND state='failed'", id))) > 0;
                completed = true;
            }
            catch (OperationCanceledException)
            {
                if (workerFailure != null)
                    failure = "Worker failure: " + workerFailure;
            }
            catch (Exception error)
            {
                failure = FileAccessNative.Describe(error);
            }
            finally
            {
                cancellation.Cancel();
                prepared.Close();
                foreach (Thread worker in fileWorkers)
                    worker.Join();
                if (publisher != null)
                    publisher.Join();
                if (decoder != null)
                    decoder.Join();
                if (!engine.Faulted)
                {
                    try
                    {
                        Write(db =>
                        {
                            Verification.Transaction(db, () =>
                            {
                                if (manifestStarted)
                                {
                                    db.Execute("UPDATE jobs SET state='pending' WHERE scan_id=? AND state='processing'", id);
                                    db.Execute("UPDATE scans SET state=?,completed_at=? WHERE id=?", completed ? (withErrors ? "complete_errors" : "complete") : failure == null ? "cancelled" : "failed", completed ? Catalog.Now() : null, id);
                                }

                                Catalog.Log(db, failure == null ? "info" : "error", "Scan summary", options == null ? "" : options.RootPath, completionSummary = Catalog.ScanCompletionSummary(db, id, completed, failure));
                            });
                            return null;
                        });
                        Refresh();
                    }
                    catch (Exception error)
                    {
                        if (failure == null)
                            failure = error.Message;
                    }
                }

                finished = true;
                engine.Update(s =>
                {
                    s.RunningScan = false;
                    s.CompletedWithErrors = withErrors;
                    if (!engine.Faulted)
                        s.Error = failure ?? s.Error;
                    s.ResumeId = completed ? "" : id;
                    s.PreparedQueueCount = 0;
                    s.RetainedBytes = 0;
                    s.Stage = engine.Faulted ? "Database stopped; scan interrupted" : completionSummary ?? (completed ? (withErrors ? "Completed with errors" : "Completed") : failure == null ? "Cancelled; resume is available" : "Scan stopped: " + failure);
                });
            }
        }

        ScanJob Claim(string kind, int ordinal)
        {
            return (ScanJob)Write(db =>
            {
                db.Execute("BEGIN IMMEDIATE");
                try
                {
                    var rows = db.Query("SELECT id,path,signature,occurrence_id FROM jobs WHERE scan_id=? AND user_ordinal=? AND kind=? AND state='pending' ORDER BY id LIMIT 1", new object[] { id, ordinal, kind }, 1);
                    if (rows.Count == 0)
                    {
                        db.Execute("COMMIT");
                        return null;
                    }

                    var row = rows[0];
                    bool full = kind == "file" && db.Scalar("SELECT 1 FROM group_occurrences o JOIN contents c ON c.id=o.content_id WHERE o.root_id=? AND o.path_key=? AND o.superseded=0 AND c.algorithm='sha256' LIMIT 1", rootId, Paths.Key((string)row[1])) != null;
                    db.Execute("UPDATE jobs SET state='processing' WHERE id=?", row[0]);
                    db.Execute("COMMIT");
                    return new ScanJob
                    {
                        Id = (long)row[0],
                        Path = (string)row[1],
                        Kind = kind,
                        User = ordinal,
                        Signature = (string)row[2],
                        Occurrence = (string)row[3],
                        RequiresFull = full
                    };
                }
                catch
                {
                    Catalog.Rollback(db);
                    throw;
                }
            });
        }

        void Retry(Action action, string stage, string path, ScanJob job)
        {
            for (int attempt = 0;; attempt++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (job != null)
                    Write(db =>
                    {
                        db.Execute("UPDATE jobs SET attempts=attempts+1 WHERE id=?", job.Id);
                        return null;
                    });
                try
                {
                    action();
                    return;
                }
                catch (Exception error)
                {
                    if (error is OperationCanceledException || cancellation.IsCancellationRequested)
                        throw new OperationCanceledException();
                    if (attempt >= 3 || !FileAccessNative.Transient(error))
                        throw;
                    int retry = attempt + 1;
                    Write(db =>
                    {
                        Catalog.Log(db, "warning", stage, path, "Retry " + retry + " of 3: " + FileAccessNative.Describe(error));
                        return null;
                    });
                    engine.Update(s => s.Stage = stage + " · retry " + retry + " of 3");
                    if (cancellation.Token.WaitHandle.WaitOne(retry == 1 ? 250 : retry == 2 ? 1000 : 3000))
                        throw new OperationCanceledException();
                }
            }
        }

        void Finish(ScanJob job, string state, Exception error)
        {
            string description = error == null ? null : FileAccessNative.Describe(error);
            Write(db =>
            {
                db.Execute("BEGIN IMMEDIATE");
                try
                {
                    db.Execute("UPDATE jobs SET state=?,error=? WHERE id=?", state, description, job.Id);
                    if (error != null)
                        Catalog.Log(db, "error", job.Kind, Full(job.Path), description);
                    db.Execute("COMMIT");
                }
                catch
                {
                    Catalog.Rollback(db);
                    throw;
                }

                return null;
            });
        }

        void Refresh()
        {
            if (engine.Faulted)
                return;
            var counts = (List<object[]>)Write(db => db.Query("SELECT kind,state,total FROM scan_counters WHERE scan_id=?", new object[] { id }, 30));
            long discovered = 0, done = Catalog.FinishedFileJobs(counts), failed = 0, pending = 0, previewFailures = 0, readFailures = 0, listingFailures = 0, skipped = 0;
            foreach (object[] row in counts)
            {
                if ((string)row[0] == "file")
                {
                    discovered += (long)row[2];
                }

                if ((string)row[1] == "failed")
                {
                    failed += (long)row[2];
                    if ((string)row[0] == "preview")
                        previewFailures += (long)row[2];
                    else if ((string)row[0] == "file")
                        readFailures += (long)row[2];
                    else
                        listingFailures += (long)row[2];
                }

                if ((string)row[0] == "file" && (string)row[1] == "skipped")
                    skipped += (long)row[2];
                if ((string)row[1] == "pending" || (string)row[1] == "processing")
                    pending += (long)row[2];
            }

            engine.Update(s =>
            {
                s.DiscoveredFiles = discovered;
                s.ProcessedFiles = done;
                s.FailedFiles = failed;
                s.PreviewFailures = previewFailures;
                s.ReadFailures = readFailures;
                s.ListingFailures = listingFailures;
                s.SkippedFiles = skipped;
                s.PendingWork = pending;
                s.RetainedBytes = prepared.Bytes;
                s.PreparedQueueCount = prepared.Count;
            });
        }
    }


}
