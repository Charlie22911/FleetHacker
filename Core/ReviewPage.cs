using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaReviewer
{
    public static partial class Catalog
    {
        internal static string Filter(PageRequest request, List<object> p)
        {
            bool draft = request.Bucket == DraftReview.Bucket, stego = request.Bucket == StegoFindings.Bucket;
            if (!draft && !stego && !new[]
            {
                "TO_REVIEW",
                "COMPLIANT",
                "NON_COMPLIANT",
                "EVIDENCE"
            }.Contains(request.Bucket))
                throw new ArgumentException("Invalid bucket");
            string where;
            if (stego)
                where = StegoFindings.Filter;
            else
            {
                p.Add(draft ? "TO_REVIEW" : request.Bucket);
                where = "g.status=? AND g.retired=0";
            }

            if (draft)
                where += " AND " + DraftReview.SuggestionFilter(request.UseGemma, request.AiScoreModel);
            if (!String.IsNullOrEmpty(request.RootId))
            {
                where += " AND (g.root_id=? OR EXISTS(SELECT 1 FROM group_occurrences filter_root WHERE filter_root.group_id=g.id AND filter_root.root_id=?))";
                p.Add(request.RootId);
                p.Add(request.RootId);
            }

            if (request.Filter == "notes")
                where += " AND length(trim(g.notes))>0";
            else if (request.Filter == "candidate")
                where += " AND EXISTS(SELECT 1 FROM contents fc WHERE fc.id=g.content_id AND fc.algorithm<>'sha256')";
            else if (request.Filter == "verified")
                where += " AND EXISTS(SELECT 1 FROM contents fc WHERE fc.id=g.content_id AND fc.algorithm='sha256')";
            else if (request.Filter == "shared")
                where += " AND (SELECT COUNT(*) FROM group_occurrences m WHERE m.group_id=g.id AND (m.superseded=0 OR NOT EXISTS(SELECT 1 FROM group_occurrences live WHERE live.group_id=g.id AND live.superseded=0)))>1";
            string occurrence = OccurrenceFilter(request, "o", p);
            string stored = String.IsNullOrEmpty(request.Search) && String.IsNullOrEmpty(request.Folder) && String.IsNullOrEmpty(request.Type) && String.IsNullOrEmpty(request.Filter) ? " OR (NOT EXISTS(SELECT 1 FROM group_occurrences x WHERE x.group_id=g.id) AND (EXISTS(SELECT 1 FROM original_links l WHERE l.group_id=g.id) OR EXISTS(SELECT 1 FROM legacy_original_links l WHERE l.group_id=g.id) OR EXISTS(SELECT 1 FROM historical_evidence h WHERE h.group_id=g.id AND h.content_id=g.content_id AND h.state='complete')))" : "";
            where += " AND (EXISTS(SELECT 1 FROM group_occurrences o WHERE " + occurrence + ")" + stored + ")";
            return where;
        }

        static string OccurrenceFilter(PageRequest request, string alias, List<object> p)
        {
            string sql = alias + ".group_id=g.id AND (" + alias + ".superseded=0 OR NOT EXISTS(SELECT 1 FROM group_occurrences live WHERE live.group_id=g.id AND live.superseded=0))";
            if (!String.IsNullOrEmpty(request.RootId))
            {
                sql += " AND " + alias + ".root_id=?";
                p.Add(request.RootId);
            }

            if (!String.IsNullOrEmpty(request.Type))
            {
                string[] extensions = Formats.Filter(request.Type.ToLowerInvariant());
                sql += " AND " + alias + ".extension IN(" + String.Join(",", extensions.Select(x => "?")) + ")";
                p.AddRange(extensions);
            }

            if (request.Filter == "renamed")
            {
                sql += " AND " + alias + ".extension<>'' AND NOT (lower(" + alias + ".name) LIKE '%.'||lower(" + alias + ".extension))";
            }

            if (!String.IsNullOrEmpty(request.Folder))
            {
                sql += " AND instr(" + alias + ".path_key,?)=1";
                p.Add(Paths.Key(request.Folder).TrimEnd('\\') + "\\");
            }

            if (!String.IsNullOrEmpty(request.Search))
            {
                sql += " AND (instr(" + alias + ".path_key,?)>0 OR instr(lower(g.reviewer),lower(?))>0 OR instr(lower(g.notes),lower(?))>0 OR EXISTS(SELECT 1 FROM contents sc WHERE sc.id=g.content_id AND instr(lower(sc.digest),lower(?))>0))";
                p.Add(Paths.Key(request.Search));
                p.Add(request.Search);
                p.Add(request.Search);
                p.Add(request.Search);
            }

            return sql;
        }

        internal static PageData Page(SqliteConnection db, PageRequest request)
        {
            if (!new[]
            {
                20,
                40,
                60,
                100,
                200
            }.Contains(request.PageSize) || request.Page < 1 || (request.CachedPreviews != null && request.CachedPreviews.Count > 200) || request.Search.Length > 512)
                throw new ArgumentException("Invalid bounded page request");
            db.Execute("BEGIN");
            try
            {
                request.UseGemma = request.GemmaAvailable && DraftReview.PrefersGemma(db);
                string criteria = DraftReview.ReadCriteria(db);
                request.AiScoreModel = request.UseGemma ? DraftReview.ScoreModel(criteria, DraftReview.ReadSide(db)) : DraftReview.Model;
                var result = request.Bucket == "EVIDENCE" ? ProtectedPage(db, request) : OrdinaryPage(db, request);
                result.GemmaCriteria = criteria;
                result.GemmaSide = DraftReview.ReadSide(db);
                result.GemmaCustomCriteria = DraftReview.ReadCustomCriteria(db);
                result.GemmaCustomThreshold = DraftReview.ReadCustomThreshold(db);
                result.UseGemma = request.UseGemma;
                result.MarqoThreshold = DraftReview.Threshold(db, false);
                result.GemmaThreshold = DraftReview.Threshold(db, true);
                result.GemmaCpuOnly = DraftReview.GemmaCpuOnly(db);
                result.AiThreshold = request.UseGemma ? result.GemmaThreshold : result.MarqoThreshold;
                result.AiTotal = DraftReview.Count(db, request.UseGemma, request.AiScoreModel);
                result.StegoTotal = StegoFindings.Count(db);
                db.Execute("COMMIT");
                return result;
            }
            catch
            {
                Rollback(db);
                throw;
            }
        }

        static PageData OrdinaryPage(SqliteConnection db, PageRequest request)
        {
            const long PagePayloadLimit = 12 * 1024 * 1024;
            const string PageLimitMessage = "This page exceeds the bounded payload limit. Choose a smaller items-per-page setting.";
            var filterArgs = new List<object>();
            string where = Filter(request, filterArgs);
            long count = Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM review_groups g WHERE " + where, filterArgs.ToArray()));
            int page = (int)Math.Min(request.Page, Math.Max(1, (count + request.PageSize - 1) / request.PageSize));
            string sort = PageOrder(request);
            var data = new PageData
            {
                Total = count,
                Page = page,
                PageSize = request.PageSize,
                Revision = Revision(db),
                Totals = Totals(db)
            };
            var queryArgs = new List<object>();
            string matching = OccurrenceFilter(request, "q", queryArgs);
            string score = request.Bucket == DraftReview.Bucket ? DraftReview.ScoreSql(request.AiScoreModel) : "NULL";
            string select = @"SELECT
    g.id AS GroupId,
    g.content_id AS ContentId,
    g.display_sequence AS Sequence,
    COALESCE(o.root_id,g.root_id) AS RootId,
    roots.path AS RootPath,
    COALESCE(o.path,'') AS RelativePath,
    COALESCE(o.name,'Stored original '||g.id) AS Name,
    COALESCE(o.extension,'') AS Extension,
    c.size AS Size,
    c.legacy_hash AS Hash,
    g.status AS Status,
    g.reviewer AS Reviewer,
    g.notes AS Notes,
    COALESCE(o.modified_ticks,0) AS ModifiedTicks,
    (SELECT COUNT(*) FROM group_occurrences n
           WHERE n.group_id=g.id AND (n.superseded=0 OR NOT EXISTS(
               SELECT 1 FROM group_occurrences live WHERE live.group_id=g.id AND live.superseded=0))) AS LocationCount,
    COALESCE(p.state,CASE WHEN o.id IS NULL THEN 'unavailable' ELSE 'pending' END) AS PreviewState,
    COALESCE(p.error,CASE WHEN o.id IS NULL THEN 'No source location is recorded; use Stored original.' END) AS PreviewError,
    p.width AS PreviewWidth,
    p.height AS PreviewHeight,
    o.file_identity AS FileIdentity,
    c.algorithm AS Algorithm,
    COALESCE(o.superseded,0) AS SourceIsHistorical,
    (EXISTS(SELECT 1 FROM original_links l WHERE l.group_id=g.id)
           OR EXISTS(SELECT 1 FROM legacy_original_links l WHERE l.group_id=g.id)) AS OriginalRetained,
    g.review_revision AS ReviewRevision,
    COALESCE(p.revision,0) AS PreviewRevision,
    (SELECT CASE
               WHEN b.state='interrupted' AND i.state IN('pending','running') THEN 'interrupted'
               WHEN i.state='pending' THEN 'queued'
               ELSE i.state END
           FROM preview_retry_items i JOIN preview_retry_batches b ON b.id=i.batch_id
           WHERE i.group_id=g.id AND i.content_id=g.content_id ORDER BY i.id DESC LIMIT 1) AS PreviewRetryState,
    " + score + @" AS AiScore,
    (NOT EXISTS(SELECT 1 FROM original_links l WHERE l.group_id=g.id)
           AND EXISTS(SELECT 1 FROM historical_evidence h
               WHERE h.group_id=g.id AND h.content_id=g.content_id AND h.state='complete')) AS HistoricalEvidence
FROM review_groups g
JOIN contents c ON c.id=g.content_id
LEFT JOIN group_occurrences o ON o.group_id=g.id AND o.id=(
    SELECT q.id FROM group_occurrences q WHERE " + matching + @"
    ORDER BY " + SourceOrder("q") + @" LIMIT 1)
JOIN source_roots roots ON roots.id=COALESCE(o.root_id,g.root_id)
LEFT JOIN previews p ON p.content_id=g.content_id
WHERE ";
            queryArgs.AddRange(filterArgs);
            queryArgs.Add(request.PageSize);
            queryArgs.Add((long)(page - 1) * request.PageSize);
            long retained = 0;
            using (var statement = db.Prepare(select + where + " ORDER BY " + sort + " LIMIT ? OFFSET ?"))
            {
                statement.Bind(queryArgs.ToArray());
                var columns = statement.ColumnOrdinals();
                while (statement.Step())
                {
                    object[] row = statement.Row();
                    foreach (object value in row)
                        retained += value is string ? ((string)value).Length * 2 : value is byte[] ? ((byte[])value).Length : 16;
                    if (retained > PagePayloadLimit)
                        throw new InvalidOperationException(PageLimitMessage);
                    data.Rows.Add(ReadMediaRow(row, columns, request.UseGemma));
                }
            }

            // Read blobs only for visible rows whose saved preview the caller does not have.
            var missing = data.Rows.Where(row =>
            {
                PreviewVersion cached;
                return request.CachedPreviews == null || !request.CachedPreviews.TryGetValue(row.GroupId, out cached) || !cached.Matches(row);
            }).ToLookup(row => row.ContentId);
            if (missing.Count != 0)
            {
                var ids = missing.Select(group => (object)group.Key).ToArray();
                string sql = "SELECT content_id,bytes FROM previews WHERE length(bytes)<=32768 AND content_id IN (" + String.Join(",", ids.Select(id => "?")) + ")";
                using (var statement = db.Prepare(sql))
                {
                    statement.Bind(ids);
                    while (statement.Step())
                    {
                        var bytes = (byte[])statement.Value(1);
                        foreach (var row in missing[(long)statement.Value(0)])
                        {
                            retained += bytes.Length;
                            if (retained > PagePayloadLimit)
                                throw new InvalidOperationException(PageLimitMessage);
                            row.PreviewBytes = bytes;
                        }
                    }
                }
            }

            return data;
        }

        static MediaRow ReadMediaRow(object[] row, Dictionary<string, int> columns, bool useGemma)
        {
            return new MediaRow
            {
                GroupId = (long)row[columns["GroupId"]],
                ContentId = (long)row[columns["ContentId"]],
                Sequence = (long)row[columns["Sequence"]],
                RootId = (string)row[columns["RootId"]],
                RootPath = (string)row[columns["RootPath"]],
                RelativePath = (string)row[columns["RelativePath"]],
                Name = (string)row[columns["Name"]],
                Extension = (string)row[columns["Extension"]],
                Size = (long)row[columns["Size"]],
                Hash = (string)row[columns["Hash"]],
                Status = (string)row[columns["Status"]],
                Reviewer = (string)row[columns["Reviewer"]],
                Notes = (string)row[columns["Notes"]],
                ModifiedTicks = (long)row[columns["ModifiedTicks"]],
                LocationCount = (long)row[columns["LocationCount"]],
                PreviewState = (string)row[columns["PreviewState"]],
                PreviewError = (string)row[columns["PreviewError"]],
                PreviewWidth = row[columns["PreviewWidth"]] == null ? 0 : Convert.ToInt32(row[columns["PreviewWidth"]]),
                PreviewHeight = row[columns["PreviewHeight"]] == null ? 0 : Convert.ToInt32(row[columns["PreviewHeight"]]),
                FileIdentity = (string)row[columns["FileIdentity"]],
                Algorithm = (string)row[columns["Algorithm"]],
                SourceIsHistorical = (long)row[columns["SourceIsHistorical"]] != 0,
                OriginalRetained = (long)row[columns["OriginalRetained"]] != 0,
                ReviewRevision = (long)row[columns["ReviewRevision"]],
                PreviewRevision = (long)row[columns["PreviewRevision"]],
                PreviewRetryState = (string)row[columns["PreviewRetryState"]],
                AiScore = row[columns["AiScore"]] == null ? (double?)null : Convert.ToDouble(row[columns["AiScore"]]),
                HistoricalEvidence = (long)row[columns["HistoricalEvidence"]] != 0,
                AiGemma = useGemma
            };
        }

        static string PageOrder(PageRequest request)
        {
            string key;
            switch (request.Sort)
            {
                case "name":
                    key = "Name COLLATE NOCASE";
                    break;
                case "folder":
                    key = "CASE WHEN instr(o.path_key,char(92))>0 THEN substr(o.path_key,1,instr(o.path_key,char(92))-1) ELSE '' END";
                    break;
                case "type":
                    key = "o.extension COLLATE NOCASE";
                    break;
                case "size":
                    key = "c.size";
                    break;
                case "modified":
                    key = "o.modified_ticks";
                    break;
                case "reviewer":
                    key = "g.reviewer COLLATE NOCASE";
                    break;
                default:
                    if (request.Bucket == StegoFindings.Bucket)
                        return StegoFindings.ScoreSql + " DESC,g.display_sequence";
                    return request.Bucket == DraftReview.Bucket ? DraftReview.ScoreSql(request.AiScoreModel) + " DESC,g.display_sequence" : "g.display_sequence";
            }

            bool descending = request.SortDescending ?? request.Sort == "size";
            return key + (descending ? " DESC" : " ASC") + ",g.display_sequence";
        }
    }
}
