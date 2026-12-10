using System;
using System.IO;
using FolderRewind.History.Domain;
using FolderRewind.History.Merge;

namespace FolderRewind.History.LocalState;

public sealed partial class MergeSessionStore
{
    private const string FileGroupRows = """
        session=$s AND revision=$p AND json_extract(data,'$.subject.sourceId')=$source
        AND json_extract(data,'$.semanticSubject.groupId')=$g
        """;

    public MergeFileValue? GetGroupManual(MergeSession session, SourceId source, string group)
    {
        using var db = Open();
        using var read = Command(db, "SELECT resolution FROM conflicts WHERE " + FileGroupRows + """

            AND EXISTS(SELECT 1 FROM semantic_override_units AS u
                WHERE u.session=conflicts.session AND u.plan=conflicts.revision AND u.id=conflicts.id) LIMIT 1
            """, ("$s", session.Id.ToString()), ("$p", session.Plan.Revision.ToString()), ("$source", source.ToString()), ("$g", group));
        if (read.ExecuteScalar() is not string value) return null;
        return Decode<MergeResolution>(value).Manual ?? throw new InvalidDataException("Invalid whole-file override.");
    }

    public MergeSession ClearGroupFile(MergeSession session, MergeConflict representative)
        => SetGroupFile(session, representative, null);

    internal MergeSession SetGroupFile(MergeSession session, MergeConflict representative, MergeFileValue? manual)
    {
        if (session.State is not (MergeSessionState.Resolving or MergeSessionState.Ready))
            throw new InvalidOperationException("File decisions are closed.");
        if (manual is not null && !ManualIsOwnedAndValid(session, manual))
            throw new InvalidDataException("Manual content is outside the session or has changed.");
        using var db = Open();
        using var tx = db.BeginTransaction();
        RequireSnapshotRevision(db, session, tx);
        using var row = Command(db, "SELECT data FROM conflicts WHERE session=$s AND revision=$p AND id=$id",
            ("$s", session.Id.ToString()), ("$p", session.Plan.Revision.ToString()), ("$id", representative.Id));
        var stored = Decode<MergeConflict>(row.ExecuteScalar() as string ?? throw new InvalidDataException("Missing file conflict."));
        if (!stored.IsTextUnit || stored.InputSignature != representative.InputSignature || !stored.CanImportFile)
            throw new InvalidDataException("File override does not match the fixed input.");
        (string, object?)[] args = [("$s", session.Id.ToString()), ("$p", session.Plan.Revision.ToString()),
            ("$source", stored.Subject.SourceId.ToString()), ("$g", stored.SemanticSubject!.GroupId)];
        if (manual is null)
        {
            using var restore = Command(db, """
                UPDATE conflicts SET resolution=(SELECT u.prior FROM semantic_override_units u
                    WHERE u.session=conflicts.session AND u.plan=conflicts.revision AND u.id=conflicts.id)
                WHERE id IN (SELECT id FROM semantic_override_units WHERE session=$s AND plan=$p) AND
                """ + " " + FileGroupRows, args);
            if (restore.ExecuteNonQuery() == 0) throw new InvalidOperationException("No whole-file override to clear.");
            using var clear = Command(db, "DELETE FROM semantic_override_units WHERE session=$s AND plan=$p AND id IN (SELECT id FROM conflicts WHERE " + FileGroupRows + ")", args);
            clear.ExecuteNonQuery();
        }
        else
        {
            // Re-import replaces only the effective file. The first import owns the decision snapshot.
            using var save = Command(db, "INSERT OR IGNORE INTO semantic_override_units SELECT session,revision,id,resolution FROM conflicts WHERE " + FileGroupRows, args);
            save.ExecuteNonQuery();
            using var apply = Command(db, """
                UPDATE conflicts SET resolution=json_object('planRevision',$p,'conflictId',id,
                    'inputSignature',json_extract(data,'$.inputSignature'),'choice',$manual,'manual',json($file))
                WHERE
                """ + " " + FileGroupRows, args);
            apply.Parameters.AddWithValue("$manual", (int)MergeResolutionChoice.Manual);
            apply.Parameters.AddWithValue("$file", Encode(manual));
            apply.ExecuteNonQuery();
        }
        var next = AdvanceResolutionRevision(db, session);
        tx.Commit();
        ResolutionTransactionCount++;
        return next;
    }
}
