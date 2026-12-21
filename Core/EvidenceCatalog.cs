using System;
using System.Collections.Generic;

namespace MediaReviewer
{
    public static partial class Catalog
    {
        // Protected cards do not require a reachable or exposed source location.
        internal static PageData ProtectedPage(SqliteConnection db, PageRequest request)
        {
            var data = new PageData
            {
                Totals = Totals(db),
                Revision = Revision(db),
                PageSize = request.PageSize
            };
            string filter = "status='EVIDENCE' AND retired=0";
            var args = new List<object>();
            if (!String.IsNullOrEmpty(request.RootId))
            {
                filter += " AND root_id=?";
                args.Add(request.RootId);
            }

            if (request.Filter == "verified")
                filter += " AND (EXISTS(SELECT 1 FROM original_links l WHERE l.group_id=g.id) OR EXISTS(SELECT 1 FROM legacy_original_links l WHERE l.group_id=g.id))";
            if (!String.IsNullOrEmpty(request.Search) || !String.IsNullOrEmpty(request.Folder) ||
                !String.IsNullOrEmpty(request.Type) || (!String.IsNullOrEmpty(request.Filter) && request.Filter != "verified"))
                filter += " AND 0";
            data.Total = Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM review_groups g WHERE " + filter, args.ToArray()));
            data.Page = (int)Math.Min(request.Page, Math.Max(1, (data.Total + request.PageSize - 1) / request.PageSize));
            args.Add(request.PageSize);
            args.Add((long)(data.Page - 1) * request.PageSize);
            const string projection = @"SELECT id AS GroupId, content_id AS ContentId, display_sequence AS Sequence,
    root_id AS RootId, review_revision AS ReviewRevision,
    (NOT EXISTS(SELECT 1 FROM original_links l WHERE l.group_id=g.id)
        AND EXISTS(SELECT 1 FROM historical_evidence h
            WHERE h.group_id=g.id AND h.content_id=g.content_id AND h.state='complete')) AS HistoricalEvidence
FROM review_groups g WHERE ";
            using (var statement = db.Prepare(projection + filter + " ORDER BY display_sequence LIMIT ? OFFSET ?"))
            {
                statement.Bind(args.ToArray());
                var columns = statement.ColumnOrdinals();
                while (statement.Step())
                {
                    long groupId = (long)statement.Value(columns["GroupId"]);
                    bool historical = (long)statement.Value(columns["HistoricalEvidence"]) != 0;
                    data.Rows.Add(new MediaRow
                    {
                        GroupId = groupId,
                        ContentId = (long)statement.Value(columns["ContentId"]),
                        Sequence = (long)statement.Value(columns["Sequence"]),
                        RootId = (string)statement.Value(columns["RootId"]),
                        RootPath = "",
                        RelativePath = "",
                        Name = (historical ? "Historical Evidence " : "Protected original ") + groupId,
                        Extension = "",
                        Hash = "",
                        Status = "EVIDENCE",
                        Reviewer = "",
                        Notes = "",
                        PreviewState = "protected",
                        PreviewError = "Unlock and inspect the saved Evidence",
                        Algorithm = historical ? "historical" : "sha256",
                        OriginalRetained = !historical,
                        HistoricalEvidence = historical,
                        ReviewRevision = (long)statement.Value(columns["ReviewRevision"])
                    });
                }
            }

            return data;
        }
    }
}
