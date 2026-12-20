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
        void Discover(ScanJob job, bool rootFiles)
        {
            var batch = new List<DiscoveryRow>();
            long retained = 0;
            try
            {
                Retry(() =>
                {
                    try
                    {
                        foreach (SourceEntry entry in FileAccessNative.Entries(Full(job.Path), cancellation.Token))
                        {
                            if (rootFiles && entry.Directory)
                                continue;
                            if (entry.Directory && options.ExcludeApplicationData && (entry.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("Application Data", StringComparison.OrdinalIgnoreCase)))
                                continue;
                            string relative = String.IsNullOrEmpty(job.Path) ? entry.Name : Path.Combine(job.Path, entry.Name);
                            string kind = entry.Directory ? "directory" : "file";
                            if (!entry.Directory)
                            {
                                string ext = Path.GetExtension(entry.Name).TrimStart('.').ToLowerInvariant();
                                if (options.ScanArchives && ext == "zip")
                                    kind = "archive";
                                else if ((options.CutoffUtcTicks > 0 && entry.ModifiedTicks < options.CutoffUtcTicks) || !options.Extensions.Contains(ext) && (!options.SniffRenamed || Formats.Supported(ext) || ext == "zip"))
                                    continue;
                            }

                            var row = new DiscoveryRow
                            {
                                Path = relative,
                                Kind = kind,
                                State = entry.Reparse ? "skipped" : "pending"
                            };
                            batch.Add(row);
                            retained += row.Cost;
                            if (batch.Count >= 32 || retained >= 1024 * 1024)
                            {
                                FlushDiscovery(batch, job.User);
                                retained = 0;
                                Backpressure(job.User);
                            }
                        }
                    }
                    finally
                    {
                        if (batch.Count > 0 && !cancellation.IsCancellationRequested)
                        {
                            FlushDiscovery(batch, job.User);
                            retained = 0;
                        }
                    }
                }, "Listing folder", Full(job.Path), job);
                Finish(job, "complete", null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                Finish(job, "failed", error);
            }
        }

        void FlushDiscovery(List<DiscoveryRow> rows, int ordinal)
        {
            var batch = new List<DiscoveryRow>(rows);
            rows.Clear();
            Write(db =>
            {
                db.Execute("BEGIN IMMEDIATE");
                try
                {
                    foreach (DiscoveryRow row in batch)
                        db.Execute("INSERT OR IGNORE INTO jobs(scan_id,user_ordinal,kind,path,path_key,state,signature) VALUES(?,?,?,?,?,?,?)", id, ordinal, row.Kind, row.Path, Paths.Key(row.Path), row.State, row.Signature);
                    db.Execute("COMMIT");
                }
                catch
                {
                    Catalog.Rollback(db);
                    throw;
                }

                return null;
            }, batch.Sum(x => x.Cost));
            engine.Update(s => s.LastProgressUtc = DateTime.UtcNow);
        }

        void Backpressure(int ordinal)
        {
            while (Convert.ToInt64(Write(db => db.Scalar("SELECT COUNT(*) FROM (SELECT id FROM jobs WHERE scan_id=? AND user_ordinal=? AND kind='file' AND state IN('pending','processing') LIMIT 161)", id, ordinal))) > 128)
            {
                Refresh();
                if (cancellation.Token.WaitHandle.WaitOne(50))
                    throw new OperationCanceledException();
            }
        }

        void DiscoverArchive(ScanJob job)
        {
            engine.Update(s => s.Stage = "Validating ZIP directory: " + job.Path);
            try
            {
                Retry(() =>
                {
                    using (var directory = new Archives.Directory(Full(job.Path), options.RootPath, cancellation.Token))
                    {
                        engine.Update(s => s.Stage = "Discovering ZIP members: " + job.Path);
                        Write(db =>
                        {
                            var stamp = directory.Stamp;
                            var saved = db.Query("SELECT archive_size,archive_ticks,archive_identity FROM archive_manifests WHERE scan_id=? AND path_key=?", new object[] { id, Paths.Key(job.Path) }, 1);
                            if (saved.Count > 0 && ((long)saved[0][0] != stamp.Size || (long)saved[0][1] != stamp.ModifiedTicks || (string)saved[0][2] != stamp.Identity))
                                throw new InvalidDataException("ZIP archive changed after saved discovery; start a fresh scan");
                            db.Execute("INSERT OR IGNORE INTO archive_manifests VALUES(?,?,?,?,?,?)", id, Paths.Key(job.Path), job.Path, stamp.Size, stamp.ModifiedTicks, stamp.Identity);
                            return null;
                        });
                        var batch = new List<DiscoveryRow>();
                        long cost = 0;
                        foreach (var member in directory.Members())
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (member.IsDirectory)
                                continue;
                            string ext = Path.GetExtension(member.Name).TrimStart('.').ToLowerInvariant();
                            if (!options.Extensions.Contains(ext) || (options.CutoffUtcTicks > 0 && member.ModifiedTicks < options.CutoffUtcTicks) || (options.ExcludeApplicationData && member.Name.Split('\\').Any(x => x.Equals("AppData", StringComparison.OrdinalIgnoreCase) || x.Equals("Application Data", StringComparison.OrdinalIgnoreCase))))
                                continue;
                            var row = new DiscoveryRow
                            {
                                Path = job.Path + Archives.Separator + member.Name,
                                Kind = "file",
                                State = "pending",
                                Signature = member.Identity
                            };
                            batch.Add(row);
                            cost += row.Cost;
                            if (batch.Count >= 32 || cost >= 1024 * 1024)
                            {
                                FlushDiscovery(batch, job.User);
                                cost = 0;
                                Backpressure(job.User);
                            }
                        }

                        if (batch.Count > 0)
                            FlushDiscovery(batch, job.User);
                        directory.Verify();
                    }
                }, "Discovering ZIP", Full(job.Path), job);
                Finish(job, "complete", null);
                engine.Update(s => s.Stage = "Fingerprinting and previewing " + job.Path);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                Finish(job, "failed", error);
            }
        }
    }
}
