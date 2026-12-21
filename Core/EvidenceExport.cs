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
        public string RequestEvidenceOriginalExport(long group, string destination, string operationId)
        {
            if (group <= 0 || String.IsNullOrEmpty(destination) || destination.Length > 32767 || String.IsNullOrEmpty(operationId) || operationId.Length > 100)
                throw new ArgumentException("Choose an original, a new output file and operation identifier");
            string target = Paths.Source(destination);
            long epoch = VaultGeneration;
            string payload = Identity.Digest("original-export\n" + group + "\n" + target);
            return EnqueueOperation("OriginalExport", (db, t, p) =>
            {
                object prior = db.Scalar("SELECT payload_hash FROM original_exports WHERE id=?", operationId);
                if (prior != null && (string)prior != payload)
                    throw new InvalidOperationException("Operation identifier has a different export payload");
                RequireVault(epoch, t);
                using (var verified = ReadOriginal(db, group, epoch, t, p, null))
                {
                    if (verified.Historical)
                        throw new InvalidOperationException("The original is unavailable. Export a protected Evidence package to retain the historical record and saved preview.");
                    if ((bool)WaitWrite(w => (object)Verification.Reconciled(w, operationId, payload)))
                    {
                        using (var source = File.OpenRead(Paths.Io(target)))
                            VerifyExportFile(source, verified.Hash, verified.Size, t, p);
                        return new OriginalReceipt
                        {
                            Kind = "OriginalExport",
                            OperationId = operationId,
                            Reconciled = true,
                            Message = "Previously committed original export confirmed."
                        };
                    }

                    WaitWrite(w =>
                    {
                        w.Execute("INSERT INTO original_exports VALUES(?,?,?,'','planned',?) ON CONFLICT(id) DO UPDATE SET state='planned' WHERE original_exports.payload_hash=excluded.payload_hash AND original_exports.state<>'complete'", operationId, payload, target, verified.Hash);
                        return null;
                    });
                    bool created = false, complete = false;
                    string identity = null;
                    try
                    {
                        using (var file = new FileStream(Paths.Io(target), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 65536, FileOptions.Asynchronous))
                        {
                            created = true;
                            identity = FileAccessNative.Stamp(file).Identity;
                            WaitWrite(w =>
                            {
                                w.Execute("UPDATE original_exports SET file_identity=?,state='writing' WHERE id=? AND payload_hash=?", identity, operationId, payload);
                                return null;
                            });
                            using (var exported = ReadOriginal(db, group, epoch, t, p, file))
                            {
                            }

                            file.Flush(true);
                            VerifyExportFile(file, verified.Hash, verified.Size, t, p);
                            RequireVault(epoch, t);
                            WaitWrite(w =>
                            {
                                Verification.Transaction(w, () =>
                                {
                                    RequireVault(epoch, t);
                                    w.Execute("UPDATE original_exports SET state='complete' WHERE id=?", operationId);
                                    w.Execute("INSERT INTO operations VALUES(?,?,?,?)", operationId, payload, Catalog.Now(), Catalog.Bump(w));
                                });
                                return null;
                            });
                            complete = true;
                        }
                    }
                    finally
                    {
                        if (!complete)
                        {
                            bool committed = false;
                            try
                            {
                                committed = (bool)WaitWrite(w => (object)Verification.Reconciled(w, operationId, payload));
                            }
                            catch
                            {
                                committed = true;
                            }

                            if (!committed)
                            {
                                bool removed = !created || FileAccessNative.DeleteOwnedFile(target, identity);
                                try
                                {
                                    WaitWrite(w =>
                                    {
                                        if (removed)
                                            w.Execute("UPDATE original_exports SET state='aborted' WHERE id=? AND state<>'complete'", operationId);
                                        else
                                            Catalog.Log(w, "warning", "Original export", target, "An incomplete output could not be safely removed; inspect its destination.");
                                        return null;
                                    });
                                }
                                catch
                                {
                                }
                            }
                        }
                    }

                    return new OriginalReceipt
                    {
                        Kind = "OriginalExport",
                        OperationId = operationId,
                        Message = "Committed verified original export: " + target
                    };
                }
            });
        }

        internal static void VerifyExportFile(FileStream file, string expected, long size, CancellationToken token, Action<long, long, string> progress)
        {
            file.Position = 0;
            byte[] buffer = new byte[1024 * 1024];
            long done = 0;
            try
            {
                using (var hash = SHA256.Create())
                {
                    int n;
                    while ((n = file.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.TransformBlock(buffer, 0, n, buffer, 0);
                        done += n;
                        progress(done, size, "export bytes verified");
                    }

                    hash.TransformFinalBlock(new byte[0], 0, 0);
                    if (done != size || EvidenceFormat.Hex(hash.Hash) != expected)
                        throw new InvalidDataException("Written original does not match the recorded full SHA-256");
                }
            }
            finally
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
        }
    }
}
