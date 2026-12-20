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
        VaultKey vaultKey;
        volatile bool vaultUnlocked, vaultExists;
        long vaultEpoch;
        readonly object vaultStateGate = new object (), vaultResultsGate = new object ();
        readonly List<EvidenceInspection> vaultResults = new List<EvidenceInspection>();
        public bool VaultUnlocked
        {
            get
            {
                return vaultUnlocked;
            }
        }

        public bool VaultExists
        {
            get
            {
                return vaultExists;
            }
        }

        public long VaultGeneration
        {
            get
            {
                return Interlocked.Read(ref vaultEpoch);
            }
        }

        void ClearVaultWorker()
        {
            if (vaultKey != null)
            {
                vaultKey.Dispose();
                vaultKey = null;
            }
        }

        void RequireVault(long epoch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!vaultUnlocked || epoch != VaultGeneration || vaultKey == null)
                throw new InvalidOperationException("Unlock the originals vault before continuing.");
        }

        long InvalidateVault()
        {
            long epoch;
            lock (vaultStateGate)
            {
                vaultUnlocked = false;
                epoch = Interlocked.Increment(ref vaultEpoch);
            }

            lock (vaultResultsGate)
            {
                foreach (var result in vaultResults)
                    result.Dispose();
                vaultResults.Clear();
            }

            lock (operationGate)
            {
                foreach (var w in operationStates.Values)
                    if (new[]
                    {
                        "Capture",
                        "OriginalRetention",
                        "EvidenceInspect",
                        "OriginalExport",
                        "VaultUnlock",
                        "VaultPasswordChange",
                        "EvidenceReclassify",
                        "EvidencePackageExport"
                    }.Contains(w.Progress.Kind))
                        CancelWork(w);
            }

            return epoch;
        }

        void TrackProtectedResult(EvidenceInspection result)
        {
            lock (vaultResultsGate)
            {
                if (!vaultUnlocked || result.Epoch != VaultGeneration)
                {
                    result.Dispose();
                    return;
                }

                vaultResults.RemoveAll(x => x.Metadata == null);
                if (vaultResults.Count >= 16)
                {
                    vaultResults[0].Dispose();
                    vaultResults.RemoveAt(0);
                }

                vaultResults.Add(result);
            }
        }

        public string RequestVaultLock()
        {
            long epoch = InvalidateVault();
            return EnqueueOperation("VaultLock", (db, t, p) =>
            {
                lock (vaultStateGate)
                {
                    if (epoch == VaultGeneration)
                    {
                        vaultUnlocked = false;
                        ClearVaultWorker();
                    }
                }

                return "Originals locked; secret views cleared.";
            });
        }

        public string RequestVaultUnlock(byte[] passwordUtf8, bool createIfMissing)
        {
            if (!vaultExists && MatchesDatabasePassword(passwordUtf8))
            {
                if (passwordUtf8 != null)
                    Array.Clear(passwordUtf8, 0, passwordUtf8.Length);
                throw new ArgumentException("Choose a Supervisor password different from the database password.");
            }

            if (passwordUtf8 == null || passwordUtf8.Length < 1 || passwordUtf8.Length > 65536)
            {
                if (passwordUtf8 != null)
                    Array.Clear(passwordUtf8, 0, passwordUtf8.Length);
                throw new ArgumentException("Enter a bounded non-empty password");
            }

            long epoch = InvalidateVault();
            return EnqueueOperation("VaultUnlock", (db, token, progress) =>
            {
                lock (vaultStateGate)
                {
                    token.ThrowIfCancellationRequested();
                    if (epoch != VaultGeneration)
                        throw new OperationCanceledException();
                    ClearVaultWorker();
                }

                VaultKey derived = null;
                try
                {
                    bool creating = db.Scalar("SELECT 1 FROM evidence_vault WHERE id=1") == null;
                    if (creating && !createIfMissing)
                        throw new InvalidOperationException("Create an originals vault first.");
                    byte[] salt = creating ? EvidenceFormat.Random(16) : null;
                    int iterations = 600000;
                    progress(0, 1, "password key derivation");
                    derived = creating ? Crypto.DeriveKey(passwordUtf8, salt, iterations) : OpenVaultKey(db, passwordUtf8, token);
                    token.ThrowIfCancellationRequested();
                    string ws = EvidenceFormat.Workspace(db);
                    byte[] expected = Encoding.UTF8.GetBytes("ImageComplianceReviewer evidence vault v1");
                    if (creating)
                    {
                        byte[] iv = EvidenceFormat.Random(12), cipher = Crypto.Encrypt(derived, iv, EvidenceFormat.CheckAad(ws), expected);
                        WaitWrite(w =>
                        {
                            token.ThrowIfCancellationRequested();
                            Verification.Transaction(w, () =>
                            {
                                w.Execute("INSERT INTO evidence_vault VALUES(1,?,?,?,?,?)", salt, iterations, iv, cipher, Catalog.Now());
                                Catalog.Bump(w);
                            });
                            return null;
                        });
                        vaultExists = true;
                    }

                    lock (vaultStateGate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (epoch != VaultGeneration)
                            throw new OperationCanceledException();
                        vaultKey = derived;
                        derived = null;
                        vaultUnlocked = true;
                    }

                    progress(1, 1, "vault unlocked");
                    return "Originals vault unlocked.";
                }
                finally
                {
                    if (derived != null)
                        derived.Dispose();
                    Array.Clear(passwordUtf8, 0, passwordUtf8.Length);
                }
            }, 1024 + passwordUtf8.Length, () => Array.Clear(passwordUtf8, 0, passwordUtf8.Length));
        }

    }
}
