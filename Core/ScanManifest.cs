using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace MediaReviewer
{
    internal sealed partial class ScanRunner
    {
        void Manifest()
        {
            var rows = new List<SourceEntry>();
            if (options.IncludeRootFiles)
                Write(db =>
                {
                    db.Execute("INSERT OR IGNORE INTO scan_users(scan_id,name,path,path_key,sort_key,state,root_files) VALUES(?,'(Root files)','','','','pending',1)", id);
                    return null;
                });
            Retry(() =>
            {
                try
                {
                    foreach (SourceEntry entry in FileAccessNative.Entries(options.RootPath, cancellation.Token))
                    {
                        if (!entry.Directory)
                            continue;
                        rows.Add(entry);
                        if (rows.Count >= 32)
                            FlushManifest(rows);
                    }
                }
                finally
                {
                    if (rows.Count > 0 && !cancellation.IsCancellationRequested)
                        FlushManifest(rows);
                }
            }, "Listing immediate user folders", options.RootPath, null);
            int next = Convert.ToInt32(Write(db => db.Scalar("SELECT COALESCE(MAX(ordinal),-1)+1 FROM scan_users WHERE scan_id=?", id)));
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var pending = (List<object[]>)Write(db => db.Query("SELECT name,path,state,root_files FROM scan_users WHERE scan_id=? AND ordinal IS NULL ORDER BY root_files DESC,sort_key,path LIMIT 32", new object[] { id }, 32));
                if (pending.Count == 0)
                    break;
                int start = next;
                next += pending.Count;
                Write(db =>
                {
                    db.Execute("BEGIN IMMEDIATE");
                    try
                    {
                        int ordinal = start;
                        foreach (object[] row in pending)
                        {
                            db.Execute("UPDATE scan_users SET ordinal=? WHERE scan_id=? AND path_key=?", ordinal, id, Paths.Key((string)row[1]));
                            if ((string)row[2] != "skipped")
                                db.Execute("INSERT OR IGNORE INTO jobs(scan_id,user_ordinal,kind,path,path_key,state) VALUES(?,?,'directory',?,?,'pending')", id, ordinal, row[1], Paths.Key((string)row[1]));
                            ordinal++;
                        }

                        db.Execute("COMMIT");
                    }
                    catch
                    {
                        Catalog.Rollback(db);
                        throw;
                    }

                    return null;
                }, pending.Sum(x => ((string)x[1]).Length * 2 + 128));
            }

            Write(db =>
            {
                db.Execute("UPDATE scans SET manifest_complete=1,state='running' WHERE id=?", id);
                return null;
            });
        }

        void FlushManifest(List<SourceEntry> rows)
        {
            var batch = new List<SourceEntry>(rows);
            rows.Clear();
            int added = (int)Write(db =>
            {
                db.Execute("BEGIN IMMEDIATE");
                try
                {
                    int changes = 0;
                    foreach (SourceEntry entry in batch)
                        changes += db.Execute("INSERT OR IGNORE INTO scan_users(scan_id,name,path,path_key,sort_key,state) VALUES(?,?,?,?,?,?)", id, entry.Name, entry.Name, Paths.Key(entry.Name), entry.Name.ToUpperInvariant(), entry.Reparse ? "skipped" : "pending");
                    db.Execute("COMMIT");
                    return changes;
                }
                catch
                {
                    Catalog.Rollback(db);
                    throw;
                }
            }, batch.Sum(x => x.Name.Length * 4 + 128));
            engine.Update(s =>
            {
                s.TotalUsers += added;
                s.Stage = "Saving user-folder manifest: " + s.TotalUsers;
                s.LastProgressUtc = DateTime.UtcNow;
            });
        }
    }
}
