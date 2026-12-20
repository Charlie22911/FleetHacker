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
        void StartWorkers()
        {
            for (int i = 0; i < options.WorkerCount; i++)
            {
                var thread = new Thread(Files)
                {
                    IsBackground = true,
                    Name = "MediaReviewer file worker " + i
                };
                fileWorkers.Add(thread);
                thread.Start();
            }

            publisher = new Thread(Publish)
            {
                IsBackground = true,
                Name = "MediaReviewer fingerprint publisher"
            };
            publisher.Start();
            decoder = new Thread(Previews)
            {
                IsBackground = true,
                Name = "MediaReviewer preview worker"
            };
            decoder.Start();
        }

        void Files()
        {
            byte[] buffer = new byte[1024 * 1024];
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    int ordinal = Volatile.Read(ref currentUser);
                    if (ordinal < 0)
                    {
                        cancellation.Token.WaitHandle.WaitOne(25);
                        continue;
                    }

                    ScanJob job = Claim("file", ordinal);
                    if (job == null)
                    {
                        cancellation.Token.WaitHandle.WaitOne(25);
                        continue;
                    }

                    Interlocked.Increment(ref activeHash);
                    try
                    {
                        FileRecord record = null;
                        Retry(() =>
                        {
                            bool archive = Archives.IsPath(job.Path);
                            string name = Path.GetFileName(archive ? Archives.Split(job.Path)[1] : job.Path);
                            var item = new FileRecord
                            {
                                CollectProperties = true,
                                RootId = rootId,
                                ScanId = id,
                                JobId = job.Id,
                                UserOrdinal = job.User,
                                RelativePath = job.Path,
                                Name = name,
                                Extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant()
                            };
                            Action<int> progress = bytes => engine.Update(s =>
                            {
                                s.BytesRead += bytes;
                                s.LastProgressUtc = DateTime.UtcNow;
                            });
                            var sniff = options.SniffRenamed && !Formats.Supported(item.Extension) ? options.Extensions : null;
                            record = archive ? Archives.Fingerprint(Full(job.Path), item, buffer, cancellation.Token, progress, options.CutoffUtcTicks, options.RootPath, job.Signature) : FileAccessNative.FingerprintScoped(Full(job.Path), item, buffer, cancellation.Token, progress, options.CutoffUtcTicks, job.RequiresFull ? MediaReviewer.FingerprintPolicy.Full() : options.FingerprintPolicy, options.RootPath, sniff);
                            if (record != null)
                                record = MatchCatalogIdentity(record, buffer);
                        }, "Fingerprinting", Full(job.Path), job);
                        if (record == null)
                            Finish(job, "skipped", null);
                        else
                        {
                            prepared.Add(record, record.PreparedCost, cancellation.Token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Finish(job, "failed", error);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeHash);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                FailWorker(error);
            }
        }

        void Publish()
        {
            var batch = new List<FileRecord>();
            long bytes = 0;
            DateTime first = DateTime.UtcNow;
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    FileRecord item = prepared.Take(cancellation.Token, 25);
                    if (item != null)
                    {
                        if (batch.Count == 0)
                            first = DateTime.UtcNow;
                        batch.Add(item);
                        bytes += item.PreparedCost;
                    }

                    if (batch.Count > 0 && (batch.Count >= 32 || bytes >= 1024 * 1024 || DateTime.UtcNow - first > TimeSpan.FromMilliseconds(250) || (prepared.Count == 0 && Volatile.Read(ref activeHash) == 0)))
                    {
                        var current = new List<FileRecord>(batch);
                        lock (reviewMatchGate)
                            Write(db =>
                            {
                                Catalog.PublishBatch(db, current);
                                return null;
                            }, bytes);
                        batch.Clear();
                        bytes = 0;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                FailWorker(error);
            }
        }

        void Previews()
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    int ordinal = Volatile.Read(ref currentUser);
                    if (ordinal < 0)
                    {
                        cancellation.Token.WaitHandle.WaitOne(25);
                        continue;
                    }

                    ScanJob job = Claim("preview", ordinal);
                    if (job == null)
                    {
                        cancellation.Token.WaitHandle.WaitOne(25);
                        continue;
                    }

                    long content = Int64.Parse(job.Signature, CultureInfo.InvariantCulture);
                    try
                    {
                        if (Convert.ToInt64(Write(db => db.Scalar("SELECT COUNT(*) FROM previews WHERE content_id=? AND state='available'", content))) > 0)
                        {
                            Finish(job, "complete", null);
                            continue;
                        }

                        object[] meta = (object[])Write(db => db.Query("SELECT size,modified_ticks,file_identity FROM bound_occurrences WHERE id=?", new object[] { job.Occurrence }, 1)[0]);
                        PreviewResult preview = null;
                        Retry(() => preview = Preview.CreateExpectedScoped(Full(job.Path), (long)meta[0], (long)meta[1], (string)meta[2], 256, 32768, cancellation.Token, options.RootPath), "Creating preview", Full(job.Path), job);
                        Write(db =>
                        {
                            db.Execute("BEGIN IMMEDIATE");
                            try
                            {
                                db.Execute("INSERT INTO previews(content_id,state,mime,width,height,bytes,decoder) VALUES(?,'available',?,?,?,?,?) ON CONFLICT(content_id) DO UPDATE SET state='available',mime=excluded.mime,width=excluded.width,height=excluded.height,bytes=excluded.bytes,error=NULL,decoder=excluded.decoder", content, preview.Mime, preview.Width, preview.Height, preview.Bytes, preview.Decoder);
                                db.Execute("UPDATE jobs SET state='complete',error=NULL WHERE id=?", job.Id);
                                Catalog.Bump(db);
                                db.Execute("COMMIT");
                            }
                            catch
                            {
                                Catalog.Rollback(db);
                                throw;
                            }

                            return null;
                        }, preview.Bytes.Length + 1024);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Write(db =>
                        {
                            db.Execute("INSERT INTO previews(content_id,state,error,decoder) VALUES(?,'unavailable',?,?) ON CONFLICT(content_id) DO UPDATE SET state='unavailable',error=excluded.error WHERE previews.state<>'available'", content, error.Message, "Offline preview pipeline");
                            return null;
                        });
                        Finish(job, "failed", error);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                FailWorker(error);
            }
        }

        void FailWorker(Exception error)
        {
            workerFailure = FileAccessNative.Describe(error);
            engine.Update(s => s.Error = "Worker stopped: " + workerFailure);
            cancellation.Cancel();
        }
    }
}
