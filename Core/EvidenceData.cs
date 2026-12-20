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
    internal sealed class RetentionSourceException : IOException
    {
        internal RetentionSourceException(Exception error) : base(error.Message, error)
        {
        }
    }

    internal sealed class OriginalSourceUnavailableException : IOException
    {
        internal OriginalSourceUnavailableException(string message, Exception error) : base(message, error)
        {
        }
    }

    public sealed class EvidenceInspection : IDisposable
    {
        public long GroupId, Epoch, Size;
        public string Hash;
        public bool Verified, Historical;
        public byte[] Metadata, Preview;
        internal string LegacyKey;
        public System.Windows.Media.Imaging.BitmapSource PreviewImage;
        public string PreviewError;
        public void Dispose()
        {
            var metadata = Interlocked.Exchange(ref Metadata, null);
            var preview = Interlocked.Exchange(ref Preview, null);
            if (metadata != null)
                Array.Clear(metadata, 0, metadata.Length);
            if (preview != null)
                Array.Clear(preview, 0, preview.Length);
            PreviewImage = null;
        }
    }

    internal sealed class OriginalReceipt
    {
        internal string OperationId, Message, Warning, Kind = "Review";
        internal long[] GroupIds;
        internal bool Reconciled, OutputPublished;
        internal Dictionary<long, long> ReviewRevisions;
    }

    internal static class EvidenceFormat
    {
        internal const int ChunkSize = 4 * 1024 * 1024;
        internal static string Quote(string s)
        {
            var b = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '\"' || c == '\\')
                    b.Append('\\').Append(c);
                else if (c < 32)
                {
                    switch (c)
                    {
                        case '\b':
                            b.Append("\\b");
                            break;
                        case '\f':
                            b.Append("\\f");
                            break;
                        case '\n':
                            b.Append("\\n");
                            break;
                        case '\r':
                            b.Append("\\r");
                            break;
                        case '\t':
                            b.Append("\\t");
                            break;
                        default:
                            b.Append("\\u").Append(((int)c).ToString("x4"));
                            break;
                    }
                }
                else
                    b.Append(c);
            }

            return b.Append('"').ToString();
        }

        internal static byte[] CheckAad(string ws)
        {
            return Encoding.UTF8.GetBytes("{\"version\":1,\"workspaceId\":" + Quote(ws) + ",\"purpose\":\"vault-check\"}");
        }

        internal static byte[] Aad(string ws, string key, string hash, string purpose, int version, string capture, long size, int count, int index = -1)
        {
            string value = "{\"version\":" + version + ",\"workspaceId\":" + Quote(ws) + ",\"decisionKey\":" + Quote(key) + ",\"hash\":" + Quote(hash);
            if (version >= 2)
                value += ",\"purpose\":" + Quote(purpose) + ",\"index\":" + (index < 0 ? "null" : index.ToString(CultureInfo.InvariantCulture)) + ",\"count\":" + (index < 0 ? "null" : count.ToString(CultureInfo.InvariantCulture));
            if (version >= 3)
                value += ",\"captureId\":" + Quote(capture) + ",\"originalSize\":" + size.ToString(CultureInfo.InvariantCulture) + ",\"chunkSize\":" + ChunkSize + ",\"chunkCount\":" + count;
            return Encoding.UTF8.GetBytes(value + "}");
        }

        internal static byte[] Random(int n)
        {
            var b = new byte[n];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(b);
            return b;
        }

        internal static string Hex(byte[] b)
        {
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        internal static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer
            {
                MaxJsonLength = 1024 * 1024,
                RecursionLimit = 64
            };
        }

        internal static string Workspace(SqliteConnection db)
        {
            return (string)db.Scalar("SELECT value FROM app_info WHERE key='workspace_id'");
        }

        internal static string Payload(ReviewRequest r)
        {
            return Identity.Digest(r.Status + "\n" + Quote(r.Reviewer) + "\n" + Quote(r.Notes) + "\n" + String.Join(",", r.GroupIds));
        }

        internal static void Validate(ReviewRequest r, bool reclassify = false)
        {
            if (r == null || r.GroupIds == null || r.GroupIds.Length < 1 || r.GroupIds.Length > 200 || r.GroupIds.Any(x => x <= 0) || (r.ExpectedRevisions != null && r.ExpectedRevisions.Count > 200) || String.IsNullOrEmpty(r.OperationId) || r.OperationId.Length > 100 || !(reclassify ? new[]
            {
                "TO_REVIEW",
                "COMPLIANT",
                "NON_COMPLIANT"
            }

            : new[]
            {
                "NON_COMPLIANT",
                "EVIDENCE"
            }

            ).Contains(r.Status) || r.Notes == null || r.Notes.Length > 16384 || r.Reviewer == null || r.Reviewer.Length > 128)
                throw new ArgumentException("Invalid bounded original-retention or Evidence action");
        }

        internal sealed class HashSink : Stream
        {
            readonly Stream output;
            readonly SHA256 sha = SHA256.Create();
            internal long Count;
            bool finished;
            internal HashSink(Stream output = null)
            {
                this.output = output;
            }

            internal string Finish()
            {
                if (!finished)
                {
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    finished = true;
                }

                return Hex(sha.Hash);
            }

            public override void Write(byte[] bytes, int offset, int count)
            {
                sha.TransformBlock(bytes, offset, count, bytes, offset);
                if (output != null)
                    output.Write(bytes, offset, count);
                Count += count;
            }

            public override bool CanRead
            {
                get
                {
                    return false;
                }
            }

            public override bool CanWrite
            {
                get
                {
                    return true;
                }
            }

            public override bool CanSeek
            {
                get
                {
                    return false;
                }
            }

            public override long Length
            {
                get
                {
                    return Count;
                }
            }

            public override long Position
            {
                get
                {
                    return Count;
                }

                set
                {
                    throw new NotSupportedException();
                }
            }

            public override void Flush()
            {
                if (output != null)
                    output.Flush();
            }

            public override int Read(byte[] b, int o, int n)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long n, SeekOrigin s)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long n)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                sha.Dispose();
                base.Dispose(disposing);
            }
        }

        internal sealed class CappedSink : Stream
        {
            internal readonly MemoryStream Buffer = new MemoryStream();
            internal long Count;
            readonly int limit;
            internal CappedSink(int limit = 1024 * 1024)
            {
                this.limit = limit;
            }

            internal byte[] Result()
            {
                return Count <= limit ? Buffer.ToArray() : Encoding.UTF8.GetBytes("{\"displayNotice\":\"Authenticated metadata exceeds the display limit; its original encrypted bytes are preserved.\"}");
            }

            public override void Write(byte[] b, int offset, int count)
            {
                int take = (int)Math.Min(count, Math.Max(0, limit - Count));
                if (take > 0)
                    Buffer.Write(b, offset, take);
                Count += count;
            }

            public override bool CanRead
            {
                get
                {
                    return false;
                }
            }

            public override bool CanWrite
            {
                get
                {
                    return true;
                }
            }

            public override bool CanSeek
            {
                get
                {
                    return false;
                }
            }

            public override long Length
            {
                get
                {
                    return Count;
                }
            }

            public override long Position
            {
                get
                {
                    return Count;
                }

                set
                {
                    throw new NotSupportedException();
                }
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] b, int o, int n)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long n, SeekOrigin s)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long n)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                Array.Clear(Buffer.GetBuffer(), 0, (int)Buffer.Length);
                Buffer.Dispose();
                base.Dispose(disposing);
            }
        }

        internal sealed class LegacySink : Stream
        {
            readonly byte[] prefix = new byte[4];
            int filled;
            long remaining = -1;
            readonly long total;
            internal readonly CappedSink Metadata = new CappedSink();
            internal readonly HashSink Original;
            internal LegacySink(long total, Stream output)
            {
                this.total = total;
                Original = new HashSink(output);
            }

            public override void Write(byte[] b, int at, int count)
            {
                while (filled < 4 && count > 0)
                {
                    prefix[filled++] = b[at++];
                    count--;
                }

                if (filled < 4)
                    return;
                if (remaining < 0)
                {
                    remaining = ((long)prefix[0] << 24) | ((long)prefix[1] << 16) | ((long)prefix[2] << 8) | prefix[3];
                    if (remaining > total - 4)
                        throw new InvalidDataException("Legacy Evidence metadata length is invalid");
                }

                int take = (int)Math.Min(count, remaining);
                if (take > 0)
                {
                    Metadata.Write(b, at, take);
                    remaining -= take;
                    at += take;
                    count -= take;
                }

                if (count > 0)
                    Original.Write(b, at, count);
            }

            internal void Complete()
            {
                if (filled != 4 || remaining != 0)
                    throw new InvalidDataException("Truncated legacy Evidence container");
            }

            public override bool CanRead
            {
                get
                {
                    return false;
                }
            }

            public override bool CanWrite
            {
                get
                {
                    return true;
                }
            }

            public override bool CanSeek
            {
                get
                {
                    return false;
                }
            }

            public override long Length
            {
                get
                {
                    return total;
                }
            }

            public override long Position
            {
                get
                {
                    return Original.Count;
                }

                set
                {
                    throw new NotSupportedException();
                }
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] b, int o, int n)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long n, SeekOrigin s)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long n)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                Metadata.Dispose();
                Original.Dispose();
                Array.Clear(prefix, 0, 4);
                base.Dispose(disposing);
            }
        }
    }
}
