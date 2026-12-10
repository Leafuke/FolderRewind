using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FolderRewind.History.LocalState;

internal sealed record MergeFileReviewCount(int Required, int Decided, bool Manual);
internal sealed record MergeReviewRow(MergeConflict Conflict, MergeResolution? Resolution, bool Automatic, MergeFileReviewCount? File = null);
internal sealed record MergeReviewPage(IReadOnlyList<MergeReviewRow> Rows, int Matching, int Total, int Unresolved, bool Grouped = false);

public sealed partial class MergeSessionStore
{
    private const string FileUnits = """
        json_extract(data,'$.semanticSubject.presentation.rendererId')='text-diff/v2'
        AND json_extract(data,'$.semanticSubject.presentation.schemaVersion')=2
        """;

    internal bool HasFileReview(MergeSession session)
    {
        using var db = Open();
        using var exists = Command(db, "SELECT 1 FROM conflicts WHERE session=$s AND revision=$r AND " + FileUnits + " LIMIT 1",
            ("$s", session.Id.ToString()), ("$r", session.Plan.Revision.ToString()));
        return exists.ExecuteScalar() is not null;
    }

    // Group before applying filters, pagination and totals. The representative identity is stable across decision changes.
    private static readonly string FileReviewIndex = """
        WITH members AS (
          SELECT id,resolution,data, CASE WHEN
        """ + " " + FileUnits + " " + """
          THEN json_extract(data,'$.semanticSubject.groupId') END AS gid,
          json_extract(data,'$.subject.sourceId') AS source,
          COALESCE(json_extract(data,'$.semanticSubject.presentation.outputPath'),json_extract(data,'$.semanticSubject.displayName.default'),json_extract(data,'$.subject.paths[0]'),'') AS path,
          COALESCE(json_extract(data,'$.semanticSubject.isAutomatic'),json_extract(data,'$.automaticDisplayOnly'),0) AS originallyAuto,
          (instr(lower(COALESCE(json_extract(data,'$.semanticSubject.displayName.default'),'')),lower($q))>0
             OR EXISTS(SELECT 1 FROM json_each(data,'$.semanticSubject.displayName.translations') WHERE instr(lower(value),lower($q))>0)
             OR EXISTS(SELECT 1 FROM json_each(data,'$.subject.paths') WHERE instr(lower(value),lower($q))>0)) AS memberMatches
          FROM conflicts WHERE session=$s AND revision=$r),
        files AS (SELECT MIN(id) AS representative,source,gid,path,
          SUM(NOT originallyAuto) AS required, SUM(NOT originallyAuto AND resolution IS NOT NULL) AS decided,
          SUM(resolution IS NULL) AS pending,
          MIN(COALESCE(json_extract(resolution,'$.choice')=$manual,0)) AS manual,
          MIN(originallyAuto AND COALESCE(json_extract(resolution,'$.choice')=$auto,1)) AS automatic,
          MAX(memberMatches OR instr(lower(path),lower($q))>0) AS matches
          FROM members GROUP BY source,gid,CASE WHEN gid IS NULL THEN id ELSE path END),
        filtered AS (SELECT * FROM files WHERE ($q='' OR matches) AND ($f='All' OR $f='Unresolved' AND pending>0
          OR $f='Resolved' AND pending=0 AND NOT automatic OR $f='Automatic' AND automatic))
        """;

    internal MergeReviewPage QueryFileReview(MergeSession session, string search, string filter, int offset, int count)
    {
        if (offset < 0 || count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        using var db = Open();
        using var query = Command(db, FileReviewIndex + """

            SELECT m.data,m.resolution,f.automatic,f.gid,f.required,f.decided,f.manual
            FROM filtered f JOIN members m ON m.id=f.representative ORDER BY f.path,f.representative LIMIT $n OFFSET $o
            """, ("$s", session.Id.ToString()), ("$r", session.Plan.Revision.ToString()), ("$q", search), ("$f", filter),
            ("$manual", (int)MergeResolutionChoice.Manual), ("$auto", (int)MergeResolutionChoice.Automatic), ("$n", count), ("$o", offset));
        var rows = new List<MergeReviewRow>();
        using (var read = query.ExecuteReader())
            while (read.Read())
                rows.Add(new(Decode<MergeConflict>(read.GetString(0)), read.IsDBNull(1) ? null : Decode<MergeResolution>(read.GetString(1)),
                    read.GetBoolean(2), read.IsDBNull(3) ? null : new(read.GetInt32(4), read.GetInt32(5), read.GetBoolean(6))));
        query.CommandText = FileReviewIndex + " SELECT (SELECT COUNT(*) FROM filtered), COUNT(*), COALESCE(SUM(pending),0) FROM files";
        using var counts = query.ExecuteReader(); counts.Read();
        return new(rows, counts.GetInt32(0), counts.GetInt32(1), counts.GetInt32(2), true);
    }

    internal string? NextFileReview(MergeSession session, string search, string? after)
    {
        using var db = Open();
        using var query = Command(db, FileReviewIndex + """

            SELECT representative FROM filtered ORDER BY
              CASE WHEN (path,representative)>(SELECT path,representative FROM files WHERE representative=$after) THEN 0 ELSE 1 END,
              path,representative LIMIT 1
            """, ("$s",session.Id.ToString()), ("$r",session.Plan.Revision.ToString()), ("$q",search), ("$f","Unresolved"),
            ("$manual",(int)MergeResolutionChoice.Manual), ("$auto",(int)MergeResolutionChoice.Automatic), ("$after",after ?? ""));
        return query.ExecuteScalar() as string;
    }

    internal IReadOnlyList<MergeReviewRow> FileUnitsFor(MergeSession session, MergeConflict representative, CancellationToken token = default)
    {
        var group = representative.SemanticSubject?.GroupId ?? throw new ArgumentException("Expected a file review group.");
        using var db = Open();
        using var query = Command(db, """
            SELECT data,resolution FROM conflicts WHERE session=$s AND revision=$r
            AND json_extract(data,'$.subject.sourceId')=$source AND json_extract(data,'$.semanticSubject.groupId')=$g
            ORDER BY json_extract(data,'$.semanticSubject.presentation.data.unitOrder'),id
            """, ("$s",session.Id.ToString()), ("$r",session.Plan.Revision.ToString()), ("$source",representative.Subject.SourceId.ToString()), ("$g",group));
        using var read = query.ExecuteReader();
        var result = new List<MergeReviewRow>();
        while (read.Read())
        {
            token.ThrowIfCancellationRequested();
            var conflict = Decode<MergeConflict>(read.GetString(0));
            var resolution = read.IsDBNull(1) ? null : Decode<MergeResolution>(read.GetString(1));
            result.Add(new(conflict,resolution,conflict.SemanticSubject?.IsAutomatic == true));
        }
        return result;
    }
}
