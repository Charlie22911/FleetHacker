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
    internal sealed class DbWork
    {
        internal Func<SqliteConnection, object> Body;
        internal TaskCompletionSource<object> Completion;
        internal Action<object> Done;
        internal Action<Exception> Failed;
        internal DateTime Queued = DateTime.UtcNow;
    }

    public sealed partial class ReviewerEngine : IDisposable
    {
        readonly BoundedQueue<DbWork> writes = new BoundedQueue<DbWork>(64, 8 * 1024 * 1024), controls = new BoundedQueue<DbWork>(16, 1024 * 1024), reads = new BoundedQueue<DbWork>(4, 512 * 1024);
        readonly BoundedQueue<UiResult> results = new BoundedQueue<UiResult>(8, 16 * 1024 * 1024);
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly object statusGate = new object ();
        readonly StatusSnapshot status = new StatusSnapshot();
        readonly Thread writer;
        readonly List<Thread> readers = new List<Thread>();
        FileStream lease;
        string path;
        readonly bool create;
        readonly string importSource;
        volatile bool ready, faulted, closing, closed, detectedHtml;
        volatile string closeStage = "";
        long viewGeneration;
        public bool Ready
        {
            get
            {
                return ready;
            }
        }

        public bool Faulted
        {
            get
            {
                return faulted;
            }
        }

        public bool Closed
        {
            get
            {
                return closed;
            }
        }

        public string CloseStage
        {
            get
            {
                return closeStage;
            }
        }

        public bool DetectedHtml
        {
            get
            {
                return detectedHtml;
            }
        }

        public string DatabasePath
        {
            get
            {
                return path;
            }
        }

        public StatusSnapshot Status
        {
            get
            {
                lock (statusGate)
                {
                    StatusSnapshot copy = status.Copy();
                    copy.QueueCount = writes.Count + controls.Count + reads.Count + status.PreparedQueueCount;
                    copy.RetainedBytes = writes.Bytes + controls.Bytes + reads.Bytes + results.Bytes + status.RetainedBytes;
                    return copy;
                }
            }
        }

        ReviewerEngine(string file, bool newDatabase, string importing = null, Func<string, SqliteConnection> backgroundReader = null, DatabaseCredentials access = null)
        {
            path = access == null ? Path.GetFullPath(file) : Paths.LocalDatabase(file);
            create = newDatabase;
            importSource = importing;
            credentials = access;
            operationReader = backgroundReader ?? (p => new SqliteConnection(p, true));
            if (access != null)
                DatabaseProtection.Register(path, access.Database);
            writer = new Thread(WriterMain)
            {
                IsBackground = true,
                Name = "MediaReviewer database writer"
            };
            try
            {
                writer.Start();
            }
            catch
            {
                if (access != null)
                {
                    DatabaseProtection.Unregister(path, access.Database);
                    access.Dispose();
                }

                throw;
            }
        }

        public static ReviewerEngine Open(string path, bool create)
        {
            return new ReviewerEngine(path, create);
        }

        public static ReviewerEngine ImportHtml(string input, string output)
        {
            return new ReviewerEngine(output, true, input);
        }

        internal void Update(Action<StatusSnapshot> action)
        {
            lock (statusGate)
                action(status);
        }

        internal Task<object> Write(Func<SqliteConnection, object> body, long bytes, bool priority)
        {
            if (faulted || stop.IsCancellationRequested)
                throw new InvalidOperationException("Database is not accepting new work: " + Status.Error);
            var item = new DbWork
            {
                Body = body,
                Completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            (priority ? controls : writes).Add(item, bytes, stop.Token);
            return item.Completion.Task;
        }

        internal object WaitWrite(Func<SqliteConnection, object> body, long bytes = 1024)
        {
            return Write(body, bytes, false).GetAwaiter().GetResult();
        }

        void Respond(UiResult result)
        {
            if (result.Evidence != null)
                TrackProtectedResult(result.Evidence);
            long cost = 512 + (result.Value == null ? 0 : result.Value.Length * 2) + (result.Error == null ? 0 : result.Error.Length * 2) + (result.Warning == null ? 0 : result.Warning.Length * 2);
            if (result.Page != null)
                foreach (MediaRow row in result.Page.Rows)
                    cost += 1024 + (row.PreviewBytes == null ? 0 : row.PreviewBytes.Length) + (row.RootPath.Length + row.RelativePath.Length + row.Name.Length + row.Notes.Length + row.Reviewer.Length) * 2;
            if (result.IdentityPreview != null)
            {
                var p = result.IdentityPreview;
                cost += 2048 + (p.SourceNotes ?? "").Length * 2 + (p.SourceReviewer ?? "").Length * 2 + (p.Message ?? "").Length * 2;
                foreach (var o in p.Outcomes)
                    cost += 512 + ((o.Notes ?? "").Length + (o.Reviewer ?? "").Length + (o.ExamplePath ?? "").Length) * 2;
            }

            if (result.Evidence != null)
            {
                var metadata = result.Evidence.Metadata;
                var preview = result.Evidence.Preview;
                var bitmap = result.Evidence.PreviewImage;
                cost += (metadata == null ? 0 : metadata.Length) + (preview == null ? 0 : preview.Length) + (bitmap == null ? 0 : (long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
            }

            if (result.PreviewRetry != null)
                cost += result.PreviewRetry.Cost;
            if (result.PreviewRetries != null)
                cost += result.PreviewRetries.Sum(x => x.Cost);
            if (result.SourceConnection != null)
                cost += result.SourceConnection.Cost;
            if (result.SourceRoots != null)
                cost += result.SourceRoots.Cost;
            if (result.Reconnection != null)
                cost += result.Reconnection.Cost;
            if (result.Inspector != null)
                cost += result.Inspector.Cost;
            if (result.Locations != null)
                cost += result.Locations.Cost;
            if (result.Preferences != null)
                cost += result.Preferences.Cost;
            if (result.StegoState != null)
                cost += 1024 + result.StegoState.Results.Count * 1024;
            if (result.ReviewRevisions != null)
                cost += 64L * result.ReviewRevisions.Count;
            if (!closing)
            {
                try
                {
                    results.Add(result, cost, stop.Token);
                    return;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (result.Evidence != null)
                result.Evidence.Dispose();
            if (result.Kind == "VideoSource")
                PlaybackProxy.Release(result.Value);
        }

        public bool TryTakeResult(out UiResult result)
        {
            result = results.Take(CancellationToken.None, 0);
            if (result != null && result.Evidence != null && (!VaultUnlocked || result.Evidence.Epoch != VaultGeneration))
            {
                result.Evidence.Dispose();
                result.Evidence = null;
                result.Success = false;
                result.Error = "Vault locked; protected result discarded.";
            }

            return result != null;
        }

        public string RequestPage(PageRequest request)
        {
            if (!ready || closing || faulted)
                throw new InvalidOperationException("Database is not ready");
            PageRequest r = request.Copy();
            string id = Guid.NewGuid().ToString("N");
            Interlocked.Exchange(ref viewGeneration, r.Generation);
            var work = new DbWork
            {
                Body = db => Catalog.Page(db, r),
                Done = value => Respond(new UiResult { RequestId = id, Kind = "Page", Generation = r.Generation, Success = true, Page = (PageData)value }),
                Failed = error => Respond(new UiResult { RequestId = id, Kind = "Page", Generation = r.Generation, Error = error.Message })
            };
            if (!reads.TryAdd(work, 4096 + (r.CachedPreviews == null ? 0 : r.CachedPreviews.Count * 64)))
                throw new InvalidOperationException("Reader queue is busy; retry the latest view shortly");
            return id;
        }

        public string RequestReview(ReviewRequest request)
        {
            RequireReportWritable();
            if (request != null && request.Status == "NON_COMPLIANT")
                return RequestOriginalRetention(request);
            if (!ready || closing || faulted)
                throw new InvalidOperationException("Database is not ready");
            ReviewRequest r = request.Copy();
            string id = Guid.NewGuid().ToString("N");
            var work = new DbWork
            {
                Body = db =>
                {
                    RequireReportWritable();
                    return Catalog.Review(db, r);
                },
                Done = value => Respond(new UiResult { RequestId = id, Kind = "Review", OperationId = r.OperationId, GroupIds = r.GroupIds, Success = true, Reconciled = value == null, ReviewRevisions = (Dictionary<long, long>)value }),
                Failed = error => Respond(new UiResult { RequestId = id, Kind = "Review", OperationId = r.OperationId, GroupIds = r.GroupIds, Error = error.Message })
            };
            long cost = 2048 + (r.Reviewer.Length + r.Notes.Length) * 2 + (r.GroupIds == null ? 0 : r.GroupIds.Length * 8);
            if (!controls.TryAdd(work, cost))
                throw new InvalidOperationException("Review queue is busy; selection is retained");
            return id;
        }

        public string RequestBackup(string output)
        {
            if (String.IsNullOrEmpty(output) || output.Length > 32767)
                throw new ArgumentException("Choose a bounded backup destination");
            return EnqueueOperation("Backup", (db, token, progress) =>
            {
                SqliteBackup.Create(db, output, token, (done, total) => progress(done, total, "pages"));
                return "Backup saved: " + output;
            }, 2048 + output.Length * 2);
        }

        void WriterMain()
        {
            SqliteConnection db = null;
            try
            {
                if (!create && importSource == null)
                {
                    path = Paths.Source(path);
                    Update(s => s.Stage = "Checking database format");
                    if (credentials == null && Interchange.DetectHtml(path, stop.Token))
                    {
                        detectedHtml = true;
                        throw new InvalidDataException("A final HTML database was detected. Choose a new local destination for its Windows copy; the original is preserved.");
                    }
                }

                path = Paths.LocalDatabase(path);
                if (create && File.Exists(Paths.Io(path)))
                    throw new IOException("Create cannot overwrite an existing file; choose a new database name.");
                if (!create && !File.Exists(Paths.Io(path)))
                    throw new FileNotFoundException("The selected database no longer exists.");
                lease = new FileStream(Paths.Io(path + ".mcr-owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (importSource != null)
                    Interchange.Import(importSource, path, stop.Token, phase => Update(s =>
                    {
                        s.Stage = phase;
                        s.LastProgressUtc = DateTime.UtcNow;
                    }));
                db = new SqliteConnection(path, false);
                Catalog.Initialize(db, create && importSource == null, stop.Token, p => Update(s =>
                {
                    s.Stage = p.Stage;
                    s.LastProgressUtc = p.LastProgressUtc;
                }));
                if (create && credentials != null)
                {
                    if (db.Scalar("SELECT 1 FROM evidence_vault WHERE id=1") == null)
                    {
                        if (credentials.Supervisor == null)
                            throw new InvalidOperationException("A Supervisor password is required to finish database setup.");
                        DatabaseProtection.CreateSupervisor(db, credentials.Supervisor);
                    }

                    if (credentials.Supervisor != null)
                        credentials.Supervisor.Dispose();
                }

                stop.Token.ThrowIfCancellationRequested();
                db.Execute("UPDATE jobs SET state='pending' WHERE state='processing'");
                db.Execute("UPDATE preview_retry_batches SET state='interrupted' WHERE state IN('queued','running')");
                db.Execute("UPDATE source_connections SET state='interrupted' WHERE state='checking'");
                db.Execute("UPDATE source_reconnect_batches SET state='interrupted' WHERE state='running'");
                // Only runs present before any worker starts are eligible for automatic cleanup.
                db.Execute("UPDATE identity_runs SET state='abandoned' WHERE state IN('checking','prepared')");
                bool recoverIdentity = db.Scalar("SELECT 1 FROM identity_runs WHERE state='abandoned' LIMIT 1") != null;
                StegoFindings.Restore(db, stop.Token);
                Update(s =>
                {
                    s.Stage = "Ready";
                    s.Revision = Catalog.Revision(db);
                    s.PublishedGroups = Catalog.Totals(db).Sum();
                    s.ResumeId = (string)db.Scalar("SELECT id FROM scans WHERE state NOT IN('complete','complete_errors') ORDER BY started_at DESC LIMIT 1") ?? "";
                });
                for (int i = 0; i < 2; i++)
                {
                    var reader = new Thread(ReaderMain)
                    {
                        IsBackground = true,
                        Name = "MediaReviewer reader " + i
                    };
                    readers.Add(reader);
                    reader.Start();
                }

                StartOperations(db);
                ready = true;
                DateTime checkpoint = DateTime.UtcNow;
                DateTime recoveryAt = checkpoint;
                while (!faulted && (!stop.IsCancellationRequested || controls.Count + writes.Count > 0))
                {
                    if (recoverIdentity && !stop.IsCancellationRequested && DateTime.UtcNow >= recoveryAt)
                    {
                        recoverIdentity = Catalog.CleanAbandonedVerificationBatch(db);
                        recoveryAt = DateTime.UtcNow.AddMilliseconds(125);
                    }

                    DbWork work = null;
                    // One scan command after every aged control burst prevents starvation.
                    if (writes.Count > 0 && DateTime.UtcNow - checkpoint > TimeSpan.FromMilliseconds(500))
                    {
                        work = writes.Take(CancellationToken.None, 0);
                        checkpoint = DateTime.UtcNow;
                    }

                    if (work == null)
                        work = controls.Take(CancellationToken.None, 0);
                    if (work == null)
                    {
                        work = writes.Take(CancellationToken.None, 25);
                        if (work != null)
                            checkpoint = DateTime.UtcNow;
                    }

                    if (work == null)
                        continue;
                    try
                    {
                        object value = work.Body(db);
                        long revision = Catalog.Revision(db);
                        Update(s =>
                        {
                            if (s.Revision != revision)
                            {
                                s.Revision = revision;
                                s.LastCommitUtc = DateTime.UtcNow;
                                s.LastProgressUtc = DateTime.UtcNow;
                                s.PublishedGroups = Catalog.Totals(db).Sum();
                            }
                        });
                        if (work.Completion != null)
                            work.Completion.TrySetResult(value);
                        if (work.Done != null)
                            work.Done(value);
                    }
                    catch (Exception error)
                    {
                        bool recoverable = false;
                        var sqlite = error as DatabaseException;
                        bool expected = sqlite != null ? sqlite.IsTransient : !(error is UncertainDatabaseStateException) && (error is IOException || error is ArgumentException || error is OperationCanceledException || error is ProtectedDetailsException || error.GetType() == typeof(InvalidOperationException));
                        if (expected)
                        {
                            try
                            {
                                db.ConfirmRollback();
                                recoverable = true;
                            }
                            catch (Exception rollbackError)
                            {
                                FailureDiagnostics.Record("Writer rollback", rollbackError);
                            }
                        }

                        if (!recoverable)
                        {
                            faulted = true;
                            ready = false;
                        }

                        if (work.Completion != null)
                            work.Completion.TrySetException(error);
                        if (work.Failed != null)
                            work.Failed(error);
                        if (!recoverable)
                            throw;
                    }

                    try
                    {
                        FileInfo wal = new FileInfo(Paths.Io(path + "-wal"));
                        if (wal.Exists)
                            Update(s => s.WalBytes = wal.Length);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            catch (Exception error)
            {
                faulted = true;
                ready = false;
                Update(s =>
                {
                    s.Stage = "Database stopped";
                    s.Error = error.Message;
                });
                stop.Cancel();
            }
            finally
            {
                writes.Close();
                controls.Close();
                reads.Close();
                DbWork work;
                while ((work = controls.Take(CancellationToken.None, 0)) != null)
                    FailAbandoned(work);
                while ((work = writes.Take(CancellationToken.None, 0)) != null)
                    FailAbandoned(work);
                if (db != null)
                    db.Dispose();
                if (lease != null)
                    lease.Dispose();
                ready = false;
            }
        }

        void FailAbandoned(DbWork work)
        {
            var error = new IOException("Database owner stopped. Reopen and reconcile operation IDs before retrying unconfirmed writes.");
            if (work.Completion != null)
                work.Completion.TrySetException(error);
            if (work.Failed != null)
                work.Failed(error);
        }

        void ReaderMain()
        {
            try
            {
                using (var db = new SqliteConnection(path, true))
                {
                    db.Script("PRAGMA query_only=ON; PRAGMA cache_size=-16384; PRAGMA mmap_size=0;");
                    while (!stop.IsCancellationRequested)
                    {
                        DbWork work = reads.Take(stop.Token, 100);
                        if (work == null)
                            continue;
                        try
                        {
                            object value = work.Body(db);
                            if (work.Done != null)
                                work.Done(value);
                        }
                        catch (Exception error)
                        {
                            if (work.Failed != null)
                                work.Failed(error);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                Update(s => s.Error = "Reader failed: " + error.Message);
            }
        }

        partial void StopScanner();
        partial void JoinScanner();
        internal void FailStop(Exception error)
        {
            faulted = true;
            ready = false;
            FailureDiagnostics.Record("UI database fail-stop", error);
            Update(s =>
            {
                s.Stage = "Database stopped";
                s.Error = "Review stopped safely. Reopen the database before continuing: " + FailureDiagnostics.Brief(error);
            });
            stop.Cancel();
            CloseAsync();
        }

        public void Dispose()
        {
            if (closed)
                return;
            closing = true;
            closeStage = "Stopping scan workers and preserving resumable checkpoints";
            results.Close();
            StopScanner();
            JoinScanner();
            closeStage = "Stopping background tasks";
            StopPlayback();
            StopStegoAnalysis();
            StopOperations();
            StopGemma();
            stop.Cancel();
            writes.Close();
            controls.Close();
            reads.Close();
            closeStage = "Finishing queued writes and closing the database writer";
            if (Thread.CurrentThread != writer)
                writer.Join();
            closeStage = "Closing database readers";
            foreach (Thread reader in readers)
                if (Thread.CurrentThread != reader)
                    reader.Join();
            if (credentials != null)
            {
                DatabaseProtection.Unregister(path, credentials.Database);
                credentials.Dispose();
            }

            closeStage = "Database closed";
            closed = true;
        }

        public void CloseAsync()
        {
            if (closing)
                return;
            var closer = new Thread(Dispose)
            {
                IsBackground = true,
                Name = "MediaReviewer shutdown"
            };
            closer.Start();
        }
    }
}
