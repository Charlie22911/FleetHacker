using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MediaReviewer
{
    public sealed partial class ReviewerEngine
    {
        public string RequestEvidenceLimit(double gigabytes)
        {
            return RequestOriginalLimits(gigabytes, 0);
        }

        void Capacity(SqliteConnection db, long additional)
        {
            long allocated = checked(Convert.ToInt64(db.Scalar("PRAGMA page_count")) * Convert.ToInt64(db.Scalar("PRAGMA page_size")));
            long wal = 0;
            try
            {
                var f = new FileInfo(Paths.Io(path + "-wal"));
                if (f.Exists)
                    wal = f.Length;
            }
            catch (IOException)
            {
            }

            OriginalStorageLimits.Read(db).CheckProjection(allocated, wal, additional, new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace);
        }

        internal void AbandonRequest(string operation, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!(bool)WaitWrite(w => (object)(w.Execute("DELETE FROM historical_evidence WHERE id=(SELECT id FROM historical_evidence WHERE request_id=? AND state<>'complete' LIMIT 1)", operation) > 0)))
                    break;
            }

            // Only the matching unfinished operation is eligible. Each deletion is bounded to one chunk.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool deleted = (bool)WaitWrite(w =>
                {
                    var rows = w.Query("SELECT c.id FROM original_captures c WHERE c.request_id=? AND c.state<>'complete' LIMIT 1", new object[] { operation }, 1);
                    if (rows.Count == 0)
                        return false;
                    string id = (string)rows[0][0];
                    Verification.Transaction(w, () =>
                    {
                        w.Execute("UPDATE original_captures SET state='abandoned' WHERE id=?", id);
                        object index = w.Scalar("SELECT chunk_index FROM original_chunks WHERE capture_id=? LIMIT 1", id);
                        if (index != null)
                            w.Execute("DELETE FROM original_chunks WHERE capture_id=? AND chunk_index=?", id, index);
                        else
                        {
                            w.Execute("DELETE FROM original_targets WHERE capture_id=?", id);
                            w.Execute("DELETE FROM original_captures WHERE id=?", id);
                        }
                    });
                    return true;
                });
                if (!deleted)
                    break;
            }

            WaitWrite(w =>
            {
                w.Execute("DELETE FROM original_targets WHERE request_id=?", operation);
                return null;
            });
        }

        void DiscardCapture(string capture, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool more = (bool)WaitWrite(w =>
                {
                    bool removedChunk = false;
                    Verification.Transaction(w, () =>
                    {
                        removedChunk = w.Execute(@"DELETE FROM original_chunks WHERE capture_id=? AND chunk_index=(
 SELECT MIN(chunk_index) FROM original_chunks WHERE capture_id=?)
 AND EXISTS(SELECT 1 FROM original_captures WHERE id=? AND state='staging')", capture, capture, capture) > 0;
                        if (!removedChunk)
                            w.Execute("DELETE FROM original_captures WHERE id=? AND state='staging'", capture);
                    });
                    return removedChunk;
                });
                if (!more)
                    return;
            }
        }

        public string RequestOriginalCleanup()
        {
            return EnqueueOperation("OriginalCleanup", (db, t, p) =>
            {
                long done = 0;
                while (true)
                {
                    t.ThrowIfCancellationRequested();
                    string request = (string)db.Scalar("SELECT request_id FROM original_captures WHERE state<>'complete' UNION ALL SELECT request_id FROM historical_evidence WHERE state<>'complete' LIMIT 1");
                    if (request == null)
                        break;
                    AbandonRequest(request, t);
                    p(++done, -1, "unfinished requests discarded");
                }

                return "Discarded hidden unfinished captures. Completed originals, historical Evidence and reviews were retained.";
            });
        }
    }
}
