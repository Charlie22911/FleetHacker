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
        public static void ValidateOriginalRetention(ReviewRequest request)
        {
            EvidenceFormat.Validate(request);
        }

        public string RequestOriginalRetention(ReviewRequest request)
        {
            return EnqueueOriginalRetention(request, false);
        }

        public string RequestRetainOriginals(long[] groupIds, Dictionary<long, long> expectedRevisions, string operationId)
        {
            RequireReportWritable();
            var request = new ReviewRequest
            {
                GroupIds = groupIds,
                ExpectedRevisions = expectedRevisions,
                OperationId = operationId,
                Status = "NON_COMPLIANT"
            };
            EvidenceFormat.Validate(request);
            if (expectedRevisions == null || groupIds.Any(x => !expectedRevisions.ContainsKey(x)))
                throw new ArgumentException("Retaining existing originals requires the selected review revisions.");
            return EnqueueOriginalRetention(request, true);
        }

        string EnqueueOriginalRetention(ReviewRequest request, bool preserveReview)
        {
            EvidenceFormat.Validate(request);
            var r = request.Copy();
            r.GroupIds = r.GroupIds.Distinct().OrderBy(x => x).ToArray();
            long epoch = VaultGeneration;
            string resultKind = preserveReview ? "OriginalRetention" : "Review";
            return EnqueueOperation(preserveReview ? "OriginalRetention" : "Capture", (db, token, progress) =>
            {
                string payload = preserveReview ? Identity.Digest("retain-existing-v1\n" + String.Join(",", r.GroupIds)) : EvidenceFormat.Payload(r);
                if ((bool)WaitWrite(w => (object)Verification.Reconciled(w, r.OperationId, payload)))
                {
                    int gaps = !preserveReview ? r.GroupIds.Length - Convert.ToInt32(db.Scalar("SELECT COUNT(*) FROM original_targets WHERE request_id=?", r.OperationId)) : 0;
                    return new OriginalReceipt
                    {
                        Kind = resultKind,
                        OperationId = r.OperationId,
                        GroupIds = r.GroupIds,
                        Reconciled = true,
                        Message = "Previously saved review confirmed.",
                        Warning = UnavailableOriginalsWarning(gaps, r.Status == "EVIDENCE")
                    };
                }

                RequireVault(epoch, token);
                WaitWrite(w =>
                {
                    object old = w.Scalar("SELECT payload_hash FROM original_requests WHERE id=?", r.OperationId);
                    if (old != null && (string)old != payload)
                        throw new InvalidOperationException("Operation identifier has a different payload");
                    w.Execute("INSERT OR IGNORE INTO original_requests VALUES(?,?,'staging',?)", r.OperationId, payload, Catalog.Now());
                    return null;
                });
                AbandonRequest(r.OperationId, token);
                int completed = 0;
                var unavailable = new Dictionary<long, object[]>();
                var historical = new Dictionary<long, string>();
                foreach (long group in r.GroupIds)
                {
                    RequireVault(epoch, token);
                    if (preserveReview && (string)db.Scalar("SELECT status FROM review_groups WHERE id=? AND retired=0", group) != "NON_COMPLIANT")
                        throw new InvalidOperationException("Retain originals is available for current Non-compliant items only. Refresh the selected cards.");
                    if ((string)db.Scalar("SELECT status FROM review_groups WHERE id=?", group) == "EVIDENCE" && r.Status != "EVIDENCE")
                        throw new InvalidOperationException("Use the authenticated Evidence reclassification action to leave Evidence.");
                    long expectedRevision = 0;
                    bool promoted = false;
                    if (r.ExpectedRevisions != null && (!r.ExpectedRevisions.TryGetValue(group, out expectedRevision) || Convert.ToInt64(db.Scalar("SELECT review_revision FROM review_groups WHERE id=?", group)) != expectedRevision))
                        throw new InvalidOperationException("A selected review changed after this action was started. Refresh its card before retaining the original.");
                    var legacy = db.Query("SELECT decision_key,hash,size FROM legacy_original_links WHERE group_id=?", new object[] { group }, 1);
                    string algorithm = (string)db.Scalar("SELECT c.algorithm FROM review_groups g JOIN contents c ON c.id=g.content_id WHERE g.id=? AND g.retired=0", group);
                    if (algorithm == null)
                        throw new InvalidOperationException("A selected card was replaced; refresh the page.");
                    var info = db.Query("SELECT g.content_id,g.legacy_key,c.digest,c.size,g.status,g.reviewed_at,g.review_revision FROM review_groups g JOIN contents c ON c.id=g.content_id WHERE g.id=? AND g.retired=0", new object[] { group }, 1)[0];
                    if ((string)info[4] == "EVIDENCE" && r.Status != "EVIDENCE")
                        throw new InvalidOperationException("Use the authenticated Evidence reclassification action to leave Evidence.");
                    if (r.ExpectedRevisions != null && (long)info[6] != expectedRevision)
                        throw new InvalidOperationException("A selected review changed before its source check. Refresh its card.");
                    if (!preserveReview && legacy.Count == 0 && db.Scalar("SELECT 1 FROM original_links l JOIN original_captures c ON c.id=l.capture_id AND c.state='complete' WHERE l.group_id=? AND c.content_id=?", group, info[0]) == null)
                    {
                        try
                        {
                            RequireAvailableOriginal(db, group, info, token);
                        }
                        catch (OriginalSourceUnavailableException error)
                        {
                            if (r.Status == "EVIDENCE")
                                historical.Add(group, CaptureHistoricalEvidence(db, r, group, info, epoch, token));
                            unavailable.Add(group, new object[] { group, null, info[0], info[4], info[5], info[6], null, null, null });
                            WaitWrite(w =>
                            {
                                Catalog.Log(w, "warning", "Historical review", "", "Group " + group + ": original unavailable; classified from its saved record. " + error.Message);
                                return null;
                            });
                            progress(++completed, r.GroupIds.Length, "items prepared");
                            continue;
                        }
                    }

                    if (algorithm != "sha256" && legacy.Count == 0)
                    {
                        var preview = VerifyFullCore(db, group, null, token, progress);
                        if (!preview.CanApply || preview.Outcomes.Count != 1 || preview.Outcomes[0].ExistingGroupId != 0)
                            throw new InvalidOperationException("Resolve this candidate with Verify full before retaining originals; differing contents or an existing full group require an explicit choice.");
                        ResolveIdentityCore(db, preview, Identity.Digest(r.OperationId + "\nverify\n" + group), token, progress);
                        promoted = true;
                    }

                    info = db.Query("SELECT g.content_id,g.legacy_key,c.digest,c.size,g.status,g.reviewed_at,g.review_revision FROM review_groups g JOIN contents c ON c.id=g.content_id WHERE g.id=? AND g.retired=0", new object[] { group }, 1)[0];
                    if (r.ExpectedRevisions != null && (long)info[6] != expectedRevision + (promoted ? 1 : 0))
                        throw new InvalidOperationException("A selected review changed while its identity was being checked; the newer decision was preserved.");
                    string capture = (string)db.Scalar("SELECT l.capture_id FROM original_links l JOIN original_captures c ON c.id=l.capture_id AND c.state='complete' WHERE l.group_id=? AND c.content_id=?", group, info[0]);
                    if (capture != null || legacy.Count != 0)
                    {
                        using (var verified = ReadOriginal(db, group, epoch, token, progress, null))
                        {
                        };
                    }
                    else
                    {
                        var captureReview = r;
                        string notice = null;
                        if (preserveReview)
                        {
                            var savedReview = Catalog.Inspector(db, group);
                            captureReview = new ReviewRequest
                            {
                                OperationId = r.OperationId,
                                Reviewer = savedReview.Reviewer,
                                Notes = savedReview.Notes
                            };
                            if (savedReview.TextReadOnly)
                                notice = "Capture details contain a bounded snapshot of saved review text. Extended imported text remains preserved in the database.";
                        }

                        try
                        {
                            capture = CaptureOriginal(db, captureReview, group, info, epoch, token, progress, notice);
                        }
                        catch (OriginalSourceUnavailableException error)
                        {
                            if (preserveReview)
                                throw;
                            if (r.Status == "EVIDENCE")
                                historical.Add(group, CaptureHistoricalEvidence(db, r, group, info, epoch, token));
                            unavailable.Add(group, new object[] { group, null, info[0], info[4], info[5], info[6], null, null, null });
                            WaitWrite(w =>
                            {
                                Catalog.Log(w, "warning", "Historical review", "", "Group " + group + ": original unavailable; classified from its saved record. " + error.Message);
                                return null;
                            });
                            progress(++completed, r.GroupIds.Length, "items prepared");
                            continue;
                        }
                    }

                    string saved = capture;
                    WaitWrite(w =>
                    {
                        w.Execute("INSERT INTO original_targets VALUES(?,?,?,?,?,?,?,?,?,?)", r.OperationId, group, saved, info[0], info[4], info[5], info[6], legacy.Count == 0 ? null : legacy[0][0], legacy.Count == 0 ? null : legacy[0][1], legacy.Count == 0 ? null : legacy[0][2]);
                        return null;
                    });
                    progress(++completed, r.GroupIds.Length, "originals prepared");
                }

                Dictionary<long, long> revisions = null;
                bool reconciled = false;
                RequireVault(epoch, token);
                WaitWrite(w =>
                {
                    Verification.Transaction(w, () =>
                    {
                        RequireVault(epoch, token);
                        if (Verification.Reconciled(w, r.OperationId, payload))
                        {
                            reconciled = true;
                            return;
                        }

                        if (!preserveReview && r.Status == "NON_COMPLIANT")
                            revisions = new Dictionary<long, long>(r.GroupIds.Length);
                        var targets = w.Query("SELECT group_id,capture_id,content_id,previous_status,reviewed_at,review_revision,legacy_key,original_hash,original_size FROM original_targets WHERE request_id=?", new object[] { r.OperationId }, 200);
                        targets.AddRange(unavailable.Values);
                        if (targets.Count != r.GroupIds.Length)
                            throw new InvalidDataException("Review preparation is incomplete");
                        foreach (var row in targets)
                        {
                            long group = (long)row[0];
                            if (w.Scalar("SELECT 1 FROM review_groups WHERE id=? AND retired=0 AND content_id=? AND status=? AND reviewed_at IS ? AND review_revision=?", group, row[2], row[3], row[4], row[5]) == null)
                                throw new InvalidOperationException("A selected review changed during capture; its newer decision was preserved.");
                            string historicalCapture;
                            if (historical.TryGetValue(group, out historicalCapture) && w.Execute("UPDATE historical_evidence SET state='complete' WHERE id=? AND request_id=? AND group_id=? AND content_id=? AND state='staging'", historicalCapture, r.OperationId, group, row[2]) != 1)
                                throw new InvalidDataException("Historical Evidence preparation is incomplete.");
                            if (row[1] != null)
                            {
                                if (w.Scalar("SELECT 1 FROM original_captures WHERE id=? AND state IN('verified','complete')", row[1]) == null)
                                    throw new InvalidDataException("A prepared original is not verified");
                                w.Execute("UPDATE original_captures SET state='complete' WHERE id=?", row[1]);
                                w.Execute("INSERT INTO original_links VALUES(?,?) ON CONFLICT(group_id) DO UPDATE SET capture_id=excluded.capture_id", group, row[1]);
                            }
                            else if (!unavailable.ContainsKey(group) && w.Scalar("SELECT 1 FROM legacy_original_links WHERE group_id=? AND decision_key=? AND hash=? AND size=?", group, row[6], row[7], row[8]) == null)
                                throw new InvalidDataException("The authenticated imported original link changed");
                            if (!preserveReview)
                            {
                                bool canUndo = revisions != null && !Catalog.HasExtendedReviewText(w, group);
                                w.Execute("UPDATE review_groups SET status=?,reviewer=?,notes=?,reviewed_at=? WHERE id=?", r.Status, r.Reviewer, r.Notes, Catalog.Now(), group);
                                ImportedFields.Delete(w, "review_groups", group, "notes");
                                ImportedFields.Delete(w, "review_groups", group, "reviewer");
                                if (canUndo)
                                    revisions.Add(group, Catalog.ReviewRevision(w, group));
                                w.Execute("INSERT INTO review_events VALUES(?,?,?,?,?,?,?,?,?)", Guid.NewGuid().ToString(), group, w.Scalar("SELECT legacy_key FROM review_groups WHERE id=?", group), row[3], r.Status, Catalog.Now(), r.Reviewer, r.Notes, r.OperationId);
                            }
                        }

                        w.Execute("UPDATE original_requests SET state='committed' WHERE id=?", r.OperationId);
                        w.Execute("INSERT INTO operations VALUES(?,?,?,?)", r.OperationId, payload, Catalog.Now(), Catalog.Bump(w));
                        Catalog.Log(w, "info", "Original retention", "", "Saved " + targets.Count + " items; " + (targets.Count - unavailable.Count) + " verified retained originals; " + unavailable.Count + " originals unavailable; operation " + r.OperationId);
                    });
                    return null;
                });
                return new OriginalReceipt
                {
                    Kind = resultKind,
                    OperationId = r.OperationId,
                    GroupIds = r.GroupIds,
                    Reconciled = reconciled,
                    ReviewRevisions = revisions,
                    Warning = UnavailableOriginalsWarning(unavailable.Count, r.Status == "EVIDENCE"),
                    Message = preserveReview ? "Committed verified encrypted originals; existing reviews preserved." : unavailable.Count == 0 ? "Committed verified encrypted originals." : "Review saved. " + UnavailableOriginalsWarning(unavailable.Count, r.Status == "EVIDENCE")
                };
            }, 4096 + (r.Notes.Length + r.Reviewer.Length) * 2 + r.GroupIds.Length * 48);
        }

        static void RequireAvailableOriginal(SqliteConnection db, long group, object[] info, CancellationToken token)
        {
            Exception last = null;
            foreach (var source in Catalog.RecordedSources(db, group, (long)info[0], false, token))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string path = Catalog.PreviewSourcePath((string)source[0], (string)source[1]);
                    using (var lease = ReadRetentionSource(() => SourceRead.Open(path, (long)info[3], (long)source[3], (string)source[4], token, (string)source[0])))
                    {
                        if (!Archives.IsPath(path))
                            ReadRetentionSource(() =>
                            {
                                lease.Validate();
                                return true;
                            });
                    }

                    return;
                }
                catch (RetentionSourceException error)
                {
                    last = error.InnerException;
                }
            }

            throw new OriginalSourceUnavailableException("No current recorded original is accessible. " + (last == null ? "" : last.Message), last);
        }

        string CaptureOriginal(SqliteConnection db, ReviewRequest r, long group, object[] info, long epoch, CancellationToken token, Action<long, long, string> progress, string reviewTextNotice = null)
        {
            long size = (long)info[3];
            int count = OriginalStorageLimits.Read(db).CheckOriginal(size);
            Capacity(db, checked(size + size / 20 + count * 4096L + 1024 * 1024));
            Exception last = null;
            foreach (var source in Catalog.RecordedSources(db, group, (long)info[0], false, token))
            {
                RequireVault(epoch, token);
                string sourcePath;
                try
                {
                    sourcePath = Catalog.PreviewSourcePath((string)source[0], (string)source[1]);
                }
                catch (InvalidDataException error)
                {
                    last = error;
                    continue;
                }

                try
                {
                    return CaptureFromSource(db, r, group, info, epoch, token, progress, reviewTextNotice, size, count, source, sourcePath);
                }
                catch (RetentionSourceException error)
                {
                    last = error.InnerException;
                }
            }

            throw new OriginalSourceUnavailableException(last == null ? "No current source is available for original retention." : "No recorded copy could be verified for original retention. " + last.Message, last);
        }

        static string UnavailableOriginalsWarning(int count, bool evidence = false)
        {
            return count <= 0 ? null : evidence ? count + " historical Evidence record" + (count == 1 ? " saved" : "s saved") + "; originals unavailable. Saved details and any previews are protected by the Supervisor password." : count + " saved item" + (count == 1 ? " was" : "s were") + " classified; original" + (count == 1 ? " is" : "s are") + " unavailable. Reconnect the source, then use Retain originals to save a copy.";
        }

        static T ReadRetentionSource<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception error)
            {
                if (!FileAccessNative.IsSourceFailure(error))
                    throw;
                throw new RetentionSourceException(error);
            }
        }

        string CaptureFromSource(SqliteConnection db, ReviewRequest r, long group, object[] info, long epoch, CancellationToken token, Action<long, long, string> progress, string reviewTextNotice, long size, int count, object[] source, string sourcePath)
        {
            SavedFileProperties properties = null;
            string capture = Guid.NewGuid().ToString("N"), ws = EvidenceFormat.Workspace(db), key = (string)info[1], hash = (string)info[2];
            WaitWrite(w =>
            {
                w.Execute("INSERT INTO original_captures(id,request_id,group_id,content_id,decision_key,hash,size,chunk_count,state,created_at) VALUES(?,?,?,?,?,?,?,?,'staging',?)", capture, r.OperationId, group, info[0], key, hash, size, count, Catalog.Now());
                return null;
            });
            // A retry reopens the same source and replaces its private staging rows.
            try
            {
                VerificationRetry(() =>
                {
                    using (var lease = ReadRetentionSource(() => SourceRead.Open(sourcePath, size, (long)source[3], (string)source[4], token, (string)source[0])))
                    using (var sha = SHA256.Create())
                    {
                        var stream = lease.Stream;
                        byte[] plain = new byte[EvidenceFormat.ChunkSize];
                        long done = 0;
                        try
                        {
                            for (int index = 0; index < count; index++)
                            {
                                RequireVault(epoch, token);
                                int length = (int)Math.Min(plain.Length, size - done), read = 0;
                                while (read < length)
                                {
                                    int n = ReadRetentionSource(() => stream.ReadAsync(plain, read, length - read, token).GetAwaiter().GetResult());
                                    if (n == 0)
                                        throw new RetentionSourceException(new InvalidDataException("Source ended during retention."));
                                    read += n;
                                }

                                sha.TransformBlock(plain, 0, length, plain, 0);
                                byte[] part = plain;
                                if (length != plain.Length)
                                {
                                    part = new byte[length];
                                    Buffer.BlockCopy(plain, 0, part, 0, length);
                                }

                                byte[] iv = EvidenceFormat.Random(12), cipher;
                                try
                                {
                                    cipher = Crypto.Encrypt(vaultKey, iv, EvidenceFormat.Aad(ws, key, hash, "chunk", 3, capture, size, count, index), part);
                                }
                                finally
                                {
                                    if (part != plain)
                                        Array.Clear(part, 0, part.Length);
                                    Array.Clear(plain, 0, plain.Length);
                                }

                                int at = index;
                                WaitWrite(w =>
                                {
                                    RequireVault(epoch, token);
                                    Capacity(w, Math.Max(0, size - done - length) + 1024 * 1024);
                                    Verification.Transaction(w, () =>
                                    {
                                        w.Execute("INSERT INTO original_chunks VALUES(?,?,?,?) ON CONFLICT(capture_id,chunk_index) DO UPDATE SET iv=excluded.iv,ciphertext=excluded.ciphertext", capture, at, iv, cipher);
                                    });
                                    return null;
                                }, cipher.Length + 4096);
                                done += length;
                                progress(done, size, "original bytes encrypted");
                            }

                            ReadRetentionSource(() =>
                            {
                                lease.Validate();
                                return true;
                            });
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            if (done != size || EvidenceFormat.Hex(sha.Hash) != hash)
                                throw new RetentionSourceException(new InvalidDataException("Source bytes no longer match the verified full SHA-256."));
                            var file = stream as FileStream;
                            properties = file == null ? SavedFileProperties.Archive(sourcePath, size, (long)source[3], (string)source[4]) : FilePropertyCapture.Read(file, sourcePath);
                            ReadRetentionSource(() =>
                            {
                                lease.Validate();
                                return true;
                            });
                        }
                        finally
                        {
                            Array.Clear(plain, 0, plain.Length);
                        }
                    }
                }, sourcePath, token);
            }
            catch (RetentionSourceException)
            {
                DiscardCapture(capture, token);
                throw;
            }

            string sourceName = Archives.IsPath((string)source[1]) ? Archives.Split((string)source[1])[1] : (string)source[1];
            var metadata = new Dictionary<string, object>
            {
                {
                    "format",
                    "media-reviewer-original/v3"
                },
                {
                    "groupId",
                    group
                },
                {
                    "decisionKey",
                    key
                },
                {
                    "capturedAt",
                    Catalog.Now()
                },
                {
                    "hashes",
                    new
                    {
                        fullSha256 = hash
                    }
                },
                {
                    "originalSize",
                    size
                },
                {
                    "chunkSize",
                    EvidenceFormat.ChunkSize
                },
                {
                    "chunkCount",
                    count
                },
                {
                    "captureId",
                    capture
                },
                {
                    "name",
                    Path.GetFileName(sourceName)
                },
                {
                    "path",
                    (string)source[1]
                },
                {
                    "rootPath",
                    (string)source[0]
                },
                {
                    "reviewer",
                    r.Reviewer
                },
                {
                    "notes",
                    r.Notes
                }
            };
            if (reviewTextNotice != null)
                metadata.Add("displayNotice", reviewTextNotice);
            if (properties != null)
                metadata.Add("fileProperties", properties);
            if (Archives.IsPath((string)source[1]))
            {
                var coordinates = Archives.Split((string)source[1]);
                metadata.Add("archivePath", coordinates[0]);
                metadata.Add("archiveEntry", coordinates[1]);
            }

            byte[] bytes = Encoding.UTF8.GetBytes(EvidenceFormat.Json().Serialize(metadata)), metadataIv = EvidenceFormat.Random(12), metadataCipher;
            try
            {
                metadataCipher = Crypto.Encrypt(vaultKey, metadataIv, EvidenceFormat.Aad(ws, key, hash, "metadata", 3, capture, size, count), bytes);
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }

            byte[] previewIv = null, previewCipher = null, preview = (byte[])db.Scalar("SELECT bytes FROM previews WHERE content_id=? AND state='available' AND length(bytes)<=32768", info[0]);
            if (preview != null)
            {
                previewIv = EvidenceFormat.Random(12);
                previewCipher = Crypto.Encrypt(vaultKey, previewIv, EvidenceFormat.Aad(ws, key, hash, "preview", 3, capture, size, count), preview);
                Array.Clear(preview, 0, preview.Length);
            }

            WaitWrite(w =>
            {
                RequireVault(epoch, token);
                Verification.Transaction(w, () =>
                {
                    if (Convert.ToInt64(w.Scalar("SELECT COUNT(*) FROM original_chunks WHERE capture_id=?", capture)) != count)
                        throw new InvalidDataException("Incomplete staged original");
                    w.Execute("UPDATE original_captures SET metadata_iv=?,metadata_ciphertext=?,preview_iv=?,preview_ciphertext=?,state='verified' WHERE id=? AND state='staging'", metadataIv, metadataCipher, previewIv, previewCipher, capture);
                });
                return null;
            }, metadataCipher.Length + (previewCipher == null ? 0 : previewCipher.Length) + 4096);
            // Authenticate stored chunks, size, order and full digest before allowing publication.
            using (var checkedOriginal = ReadNativeOriginal(db, capture, group, epoch, token, progress, null, true))
            {
            }

            return capture;
        }
    }
}
