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
        public string RequestEvidenceInspect(long groupId)
        {
            if (groupId <= 0)
                throw new ArgumentException("Choose an original");
            long epoch = VaultGeneration;
            return EnqueueOperation("EvidenceInspect", (db, t, p) =>
            {
                var result = ReadOriginal(db, groupId, epoch, t, p, null);
                try
                {
                    if (result.Preview != null)
                    {
                        try
                        {
                            result.PreviewImage = MediaLoader.Decode(result.Preview, 256, t);
                        }
                        catch (Exception error)
                        {
                            result.PreviewError = "Original verified; saved thumbnail unavailable: " + error.Message;
                        }
                    }

                    RequireVault(epoch, t);
                    return result;
                }
                catch
                {
                    result.Dispose();
                    throw;
                }
            });
        }

        EvidenceInspection ReadOriginal(SqliteConnection db, long group, long epoch, CancellationToken token, Action<long, long, string> progress, Stream output)
        {
            RequireVault(epoch, token);
            string capture = (string)db.Scalar("SELECT capture_id FROM original_links WHERE group_id=?", group);
            if (capture != null)
                return ReadNativeOriginal(db, capture, group, epoch, token, progress, output, false);
            string history = HistoricalEvidence.CaptureId(db, group);
            if (history != null)
            {
                if (output != null)
                    throw new InvalidOperationException("The original is unavailable. This Evidence contains saved historical details and any available preview.");
                return ReadHistoricalEvidence(db, group, history, epoch, token);
            }

            var result = ReadLegacyOriginal(db, group, epoch, token, progress, output);
            try
            {
                var links = db.Query("SELECT decision_key,hash,size FROM legacy_original_links WHERE group_id=?", new object[] { group }, 1);
                if (links.Count != 0 && ((string)links[0][0] != result.LegacyKey || (string)links[0][1] != result.Hash || (long)links[0][2] != result.Size))
                    throw new InvalidDataException("Authenticated imported original does not match its retained link");
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        EvidenceInspection ReadNativeOriginal(SqliteConnection db, string capture, long group, long epoch, CancellationToken token, Action<long, long, string> progress, Stream output, bool staged)
        {
            var rows = db.Query("SELECT decision_key,hash,size,chunk_count,metadata_iv,metadata_ciphertext,preview_iv,preview_ciphertext,state FROM original_captures WHERE id=?", new object[] { capture }, 1);
            if (rows.Count == 0 || ((string)rows[0][8] != "complete" && !(staged && (string)rows[0][8] == "verified")))
                throw new InvalidDataException("No completed retained original is available");
            var r = rows[0];
            string key = (string)r[0], hash = (string)r[1], ws = EvidenceFormat.Workspace(db);
            long size = (long)r[2];
            int count = checked((int)(long)r[3]);
            if (db.Scalar("SELECT 1 FROM original_captures c JOIN review_groups g ON g.id=c.group_id JOIN contents k ON k.id=g.content_id WHERE c.id=? AND g.id=? AND g.legacy_key=c.decision_key AND g.content_id=c.content_id AND k.algorithm='sha256' AND k.digest=c.hash", capture, group) == null)
                throw new InvalidDataException("Retained original is not bound to the selected card and full identity");
            if (size < 0 || count != (size + EvidenceFormat.ChunkSize - 1) / EvidenceFormat.ChunkSize)
                throw new InvalidDataException("Original manifest size or chunk count is invalid");
            RequireVault(epoch, token);
            var result = new EvidenceInspection
            {
                GroupId = group,
                Epoch = epoch,
                Hash = hash,
                Size = size
            };
            try
            {
                result.Metadata = Crypto.Decrypt(vaultKey, (byte[])r[4], EvidenceFormat.Aad(ws, key, hash, "metadata", 3, capture, size, count), (byte[])r[5]);
                var meta = EvidenceFormat.Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(result.Metadata));
                if (Convert.ToInt64(meta["originalSize"]) != size || Convert.ToInt32(meta["chunkCount"]) != count || Convert.ToInt32(meta["chunkSize"]) != EvidenceFormat.ChunkSize || (string)meta["captureId"] != capture || Convert.ToInt64(meta["groupId"]) != group || (string)meta["decisionKey"] != key || (string)((Dictionary<string, object>)meta["hashes"])["fullSha256"] != hash)
                    throw new InvalidDataException("Authenticated original metadata disagrees with its manifest or selected card");
                if (r[6] != null)
                    result.Preview = Crypto.Decrypt(vaultKey, (byte[])r[6], EvidenceFormat.Aad(ws, key, hash, "preview", 3, capture, size, count), (byte[])r[7]);
                if (Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM original_chunks WHERE capture_id=?", capture)) != count)
                    throw new InvalidDataException("Missing or extra original chunks");
                using (var sink = new EvidenceFormat.HashSink(output))
                {
                    for (int index = 0; index < count; index++)
                    {
                        RequireVault(epoch, token);
                        var chunks = db.Query("SELECT iv,ciphertext FROM original_chunks WHERE capture_id=? AND chunk_index=?", new object[] { capture, index }, 1);
                        if (chunks.Count != 1)
                            throw new InvalidDataException("Original chunk sequence is incomplete");
                        byte[] plain = Crypto.Decrypt(vaultKey, (byte[])chunks[0][0], EvidenceFormat.Aad(ws, key, hash, "chunk", 3, capture, size, count, index), (byte[])chunks[0][1]);
                        try
                        {
                            if (plain.Length != Math.Min(EvidenceFormat.ChunkSize, size - sink.Count))
                                throw new InvalidDataException("Truncated original chunk");
                            sink.Write(plain, 0, plain.Length);
                        }
                        finally
                        {
                            Array.Clear(plain, 0, plain.Length);
                        }

                        progress(sink.Count, size, "original bytes authenticated");
                    }

                    if (sink.Count != size || sink.Finish() != hash)
                        throw new InvalidDataException("Retained original does not match its recorded full SHA-256");
                }

                RequireVault(epoch, token);
                result.Verified = true;
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        byte[] DecryptLegacyField(SqliteConnection db, string table, long row, string column, byte[] iv, byte[] aad, CancellationToken token)
        {
            using (var sink = new EvidenceFormat.CappedSink())
            {
                // This operation owns the logical immutable payload; supported writers never mutate imported ciphertext.
                Crypto.DecryptVerifiedStream(vaultKey, () => ImportedFields.Open(db, table, row, column), iv, aad, sink, token);
                return sink.Result();
            }
        }

        EvidenceInspection ReadLegacyOriginal(SqliteConnection db, long group, long epoch, CancellationToken token, Action<long, long, string> progress, Stream output)
        {
            if (db.Scalar("SELECT 1 FROM imported_fields f JOIN import_extensions e ON e.rowid=f.owner_rowid WHERE f.owner_table='import_extensions' AND e.kind='identity_aliases' AND f.column_name IN('old_key','group_key') LIMIT 1") != null || db.Scalar("SELECT 1 FROM review_groups WHERE id=? AND length(legacy_key)>4096", group) != null)
                throw new InvalidOperationException("Protected identity links contain oversized fields; their original records are preserved but cannot be resolved safely.");
            const string linked = @"WITH RECURSIVE linked(key) AS (SELECT legacy_key FROM review_groups WHERE id=? UNION SELECT a.old_key FROM identity_aliases a JOIN linked l ON a.group_key=l.key WHERE length(a.old_key)<=4096 LIMIT 1001) ";
            var guard = db.Query(linked + @"SELECT COUNT(*),COALESCE(MAX(EXISTS(SELECT 1 FROM identity_aliases a WHERE a.group_key=l.key AND length(a.old_key)>4096)),0) FROM linked l", new object[] { group }, 1)[0];
            if ((long)guard[0] > 1000 || (long)guard[1] != 0)
                throw new InvalidOperationException("Protected identity links exceed the bounded resolver limit; their original records are preserved.");
            var keys = db.Query(linked + @"
SELECT key FROM linked WHERE EXISTS(SELECT 1 FROM evidence_manifests WHERE decision_key=key) OR EXISTS(SELECT 1 FROM evidence_items WHERE decision_key=key) LIMIT 2", new object[] { group }, 2);
            if (keys.Count != 1 || ((string)keys[0][0]).Length > 4096)
                throw new InvalidOperationException("No unambiguous retained original is available for this card. Its imported protected records are preserved.");
            string key = (string)keys[0][0], ws = EvidenceFormat.Workspace(db);
            var rows = db.Query("SELECT rowid,hash,metadata_iv,preview_iv,original_size,chunk_size,chunk_count,version FROM evidence_manifests WHERE decision_key=?", new object[] { key }, 1);
            var result = new EvidenceInspection
            {
                GroupId = group,
                Epoch = epoch,
                LegacyKey = key
            };
            try
            {
                if (rows.Count > 0)
                {
                    var r = rows[0];
                    long row = (long)r[0], size = (long)r[4], width = (long)r[5], count = (long)r[6];
                    string hash = (string)r[1];
                    if ((long)r[7] != 2 || size < 0 || width < 1 || width > EvidenceFormat.ChunkSize || count < 0 || count > 1000000 || (size == 0) != (count == 0))
                        throw new InvalidDataException("Unsupported legacy Evidence manifest");
                    result.Hash = hash;
                    result.Size = size;
                    result.Metadata = DecryptLegacyField(db, "evidence_manifests", row, "metadata_ciphertext", (byte[])r[2], EvidenceFormat.Aad(ws, key, hash, "metadata", 2, null, size, (int)count), token);
                    if (r[3] != null)
                    {
                        byte[] preview = DecryptLegacyField(db, "evidence_manifests", row, "preview_ciphertext", (byte[])r[3], EvidenceFormat.Aad(ws, key, hash, "preview", 2, null, size, (int)count), token);
                        if (preview.Length <= 32768)
                            result.Preview = preview;
                        else
                            Array.Clear(preview, 0, preview.Length);
                    }

                    if (Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM evidence_chunks WHERE decision_key=?", key)) != count)
                        throw new InvalidDataException("Missing or extra Evidence chunks");
                    using (var sink = new EvidenceFormat.HashSink(output))
                    {
                        for (int index = 0; index < count; index++)
                        {
                            RequireVault(epoch, token);
                            var chunks = db.Query("SELECT rowid,iv FROM evidence_chunks WHERE decision_key=? AND chunk_index=?", new object[] { key, index }, 1);
                            if (chunks.Count != 1)
                                throw new InvalidDataException("Incomplete Evidence chunk sequence");
                            using (var source = ImportedFields.Open(db, "evidence_chunks", (long)chunks[0][0], "ciphertext"))
                            {
                                if (source.Length < 16 || source.Length > width + 16)
                                    throw new InvalidDataException("Invalid Evidence chunk size");
                                Crypto.DecryptVerifiedStream(vaultKey, () => ImportedFields.Open(db, "evidence_chunks", (long)chunks[0][0], "ciphertext"), (byte[])chunks[0][1], EvidenceFormat.Aad(ws, key, hash, "chunk", 2, null, size, (int)count, index), sink, token);
                            }

                            progress(sink.Count, size, "imported original bytes authenticated");
                        }

                        if (sink.Count != size || sink.Finish() != hash)
                            throw new InvalidDataException("Imported Evidence full SHA-256 or size does not match its original");
                    }
                }
                else
                {
                    var r = db.Query("SELECT rowid,hash,iv FROM evidence_items WHERE decision_key=?", new object[] { key }, 1)[0];
                    long row = (long)r[0];
                    result.Hash = (string)r[1];
                    long length;
                    using (var source = ImportedFields.Open(db, "evidence_items", row, "ciphertext"))
                        length = source.Length - 16;
                    if (length < 4)
                        throw new InvalidDataException("Truncated legacy Evidence");
                    using (var sink = new EvidenceFormat.LegacySink(length, output))
                    {
                        Crypto.DecryptVerifiedStream(vaultKey, () => ImportedFields.Open(db, "evidence_items", row, "ciphertext"), (byte[])r[2], EvidenceFormat.Aad(ws, key, result.Hash, null, 1, null, 0, 0), sink, token);
                        sink.Complete();
                        if (sink.Original.Finish() != result.Hash)
                            throw new InvalidDataException("Imported Evidence full SHA-256 does not match its original");
                        result.Size = sink.Original.Count;
                        result.Metadata = sink.Metadata.Result();
                        progress(result.Size, result.Size, "legacy original bytes authenticated");
                    }
                }

                RequireVault(epoch, token);
                result.Verified = true;
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
    }
}
