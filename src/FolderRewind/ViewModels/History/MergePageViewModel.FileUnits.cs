using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed class MergeFileUnit
{
    internal MergeReviewRow Row { get; }
    internal JsonElement Range { get; }
    internal string Kind { get; }
    public string Title { get; }
    public string Status { get; }
    public string MenuLabel => Title + " · " + Status;

    internal MergeFileUnit(MergeReviewRow row)
    {
        Row = row;
        var subject = row.Conflict.SemanticSubject!;
        var data = subject.Presentation!.Data;
        Kind = data.TryGetProperty("unitKind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString()! : "";
        Range = data.TryGetProperty("conflicts",out var ranges) && ranges.ValueKind == JsonValueKind.Array && ranges.GetArrayLength() > 0 ? ranges[0] : default;
        var pointer = Pointer;
        Title = Kind switch
        {
            "line" => I18n.Format("MergeUnits_Line", Span("base") ?? Span("ours") ?? Span("theirs") ?? "—"),
            "json" when pointer is not null => pointer.Length != 0 ? pointer : I18n.GetString("FileCompare_JsonRoot"),
            "encoding" or "lineEndings" or "finalNewline" or "whole-file" or "automatic" => I18n.GetString("MergeUnits_Kind_" + Kind),
            _ => I18n.PickBest(subject.DisplayName.Translations, subject.DisplayName.Default) ?? subject.DisplayName.Default
        };
        Status = row.Resolution?.Choice is { } choice ? I18n.GetString("Merge_" + choice) : I18n.GetString("MergeWorkspace_Unresolved");
    }
    internal string? Pointer => Range.ValueKind == JsonValueKind.Object && Range.TryGetProperty("pointer",out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    internal int? Number(string key) => Range.ValueKind == JsonValueKind.Object && Range.TryGetProperty(key,out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int value) ? value : null;
    private string? Span(string side)
    {
        if (Number(side+"Start") is not { } start) return null;
        var count = Number(side+"Count") ?? 1;
        return count <= 1 ? start.ToString() : $"{start}–{(long)start + count - 1}";
    }
    internal bool Allows(MergeResolutionChoice choice) => !Row.Automatic && MergeSessionStore.SemanticChoiceAllowed(Row.Conflict.SemanticSubject!, choice);
}

public sealed partial class MergePageViewModel
{
    public bool ShowUnitFile => SelectedChange?.IsFileGroup == true;
    public bool FileOverridden => SelectedChange?.File?.Manual == true;
    public IReadOnlyList<MergeFileUnit> Units { get; private set; } = [];
    private MergeFileUnit? _currentUnit;
    private string? _lastUnitId;
    private IReadOnlyDictionary<MergeInputSide, MergeFilePreview>? _unitSides;
    private CancellationTokenSource? _unitRead;
    private bool _showUnitCandidate;
    private bool _hasUnitCandidate;
    public bool UnitCandidateMode
    {
        get => FileOverridden || (_hasUnitCandidate && _showUnitCandidate);
        set { if (SetProperty(ref _showUnitCandidate,value)) Notify(); }
    }
    public bool ShowUnitEditor => !FileOverridden && !ShowUnitResult;
    public bool ShowUnitResult => _hasUnitCandidate && UnitCandidateMode;
    public bool CanSwitchUnitView => _hasUnitCandidate && !FileOverridden;
    public string UnitTargetHeading => I18n.Format("MergeUnits_TargetHeading", OursLabel);
    public string UnitSourceHeading => I18n.Format("MergeUnits_SourceHeading", TheirsLabel);
    public string UnitPendingText => SelectedChange?.File is { Manual: false } file && file.Decided < file.Required
        ? I18n.Format("MergeUnits_Pending", file.Required - file.Decided) : "";
    public bool CanRevokeFile => CanResolve && FileOverridden;
    public bool CanChooseFile => CanResolve && !FileOverridden && Units.Any(u => !u.Row.Automatic);
    public bool CanChooseUnit => CanResolve && !FileOverridden && CurrentUnit is { Row.Automatic: false };
    public bool CanClearUnit => CanChooseUnit && CurrentUnit!.Row.Resolution is not null;
    public bool CanUseUnitOurs => CanChooseUnit && CurrentUnit!.Allows(MergeResolutionChoice.Ours);
    public bool CanUseUnitTheirs => CanChooseUnit && CurrentUnit!.Allows(MergeResolutionChoice.Theirs);
    public bool CanUseUnitBase => CanChooseUnit && CurrentUnit!.Allows(MergeResolutionChoice.Base);
    public string UnitBaseText { get; private set; } = "";
    public string UnitOursText { get; private set; } = "";
    public string UnitTheirsText { get; private set; } = "";
    public MergeFileUnit? CurrentUnit
    {
        get => _currentUnit;
        set
        {
            if (value is null || !Units.Contains(value) || ReferenceEquals(_currentUnit,value)) return;
            _currentUnit = value; _lastUnitId = value.Row.Conflict.Id;
            RefreshUnitContent(); Notify();
        }
    }

    private void ResetUnitPreview()
    {
        _unitRead?.Cancel(); _unitRead?.Dispose(); _unitRead = null;
        _currentUnit = null; _unitSides = null; Units = [];
        _hasUnitCandidate = false;
        UnitBaseText = ""; UnitOursText = ""; UnitTheirsText = "";
    }
    private void ShowFileUnits(IReadOnlyList<MergeReviewRow> rows, SemanticFilePreview preview)
    {
        PreviewNotice = "";
        _unitSides = preview.Sides;
        Units = rows.Select(x => new MergeFileUnit(x)).ToArray();
        _currentUnit = Units.FirstOrDefault(u => u.Row.Conflict.Id == _lastUnitId)
            ?? Units.FirstOrDefault(u => u.Row.Resolution is null) ?? Units.FirstOrDefault();
        _lastUnitId = _currentUnit?.Row.Conflict.Id;
        _hasUnitCandidate = preview.Candidate is not null;
        if (!_hasUnitCandidate) _showUnitCandidate = false;
        CandidateText = preview.Candidate is { } candidate ? Contents(candidate) : "";
        CanExportCandidate = preview.Candidate is { Kind: not (MergePreviewKind.Missing or MergePreviewKind.Unavailable) };
        RefreshUnitContent();
    }
    private void RefreshUnitContent()
    {
        if (_currentUnit is not { } unit || _unitSides is not { } sides || _preview is null) return;
        _unitRead?.Cancel(); _unitRead?.Dispose();
        _unitRead = CancellationTokenSource.CreateLinkedTokenSource(_preview.Token);
        UnitBaseText = ""; UnitOursText = ""; UnitTheirsText = "";
        TaskObserver.Observe(ReadUnitAsync(unit, sides, _unitRead.Token), "Merge item preview");
    }

    private async Task ReadUnitAsync(MergeFileUnit unit, IReadOnlyDictionary<MergeInputSide, MergeFilePreview> sides, CancellationToken token)
    {
        try
        {
            var texts = await Task.Run(() => Enum.GetValues<MergeInputSide>().ToDictionary(side => side, side =>
            {
                token.ThrowIfCancellationRequested();
                return Content(unit, sides[side], side.ToString().ToLowerInvariant());
            }), token);
            if (token.IsCancellationRequested || !ReferenceEquals(unit, CurrentUnit)) return;
            UnitBaseText = texts[MergeInputSide.Base]; UnitOursText = texts[MergeInputSide.Ours]; UnitTheirsText = texts[MergeInputSide.Theirs];
            Notify();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ReportError(ex); }
    }

    private const int UnitDisplayCharacters = 12_000;
    private static string DisplayExcerpt(string value) => value.Length <= UnitDisplayCharacters ? value
        : value[..UnitDisplayCharacters] + Environment.NewLine + I18n.GetString("FileCompare_Truncated");

    private static string Content(MergeFileUnit unit, MergeFilePreview side, string role)
    {
        if (side.Kind == MergePreviewKind.Missing) return I18n.GetString("MergeUnits_Absent");
        if (unit.Kind is "encoding" or "lineEndings" or "finalNewline")
        {
            var info = side.TextFormat;
            var data = unit.Row.Conflict.SemanticSubject!.Presentation!.Data;
            if (info is null && data.TryGetProperty("formats",out var formats) && formats.ValueKind == JsonValueKind.Object
                && formats.TryGetProperty(role,out var format) && format.ValueKind == JsonValueKind.Object)
            {
                try { info = format.Deserialize<FileTextFormat>(JsonSerializerOptions.Web); } catch (JsonException) { }
            }
            if (info is null) return Describe(side);
            return unit.Kind switch
            {
                "encoding" => info.Encoding + " · " + I18n.GetString(info.HasBom ? "FileCompare_WithBom" : "FileCompare_WithoutBom"),
                "lineEndings" => info.LineEndings,
                _ => I18n.GetString(info.HasFinalNewline ? "FileCompare_FinalNewline" : "FileCompare_NoFinalNewline")
            };
        }
        if (unit.Kind == "line" && unit.Number(role+"Start") is { } first && unit.Number(role+"Count") is { } count && first > 0 && count >= 0)
        {
            if (count == 0) return I18n.GetString("MergeUnits_EmptyRange");
            using var reader = new StringReader(side.Text);
            for (var i = 1; i < first; i++)
                if (reader.ReadLine() is null) return I18n.GetString("MergeUnits_Limited");
            var result = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var line = reader.ReadLine();
                if (line is null) return I18n.GetString("MergeUnits_Limited");
                if (i > 0) result.Append('\n');
                result.Append(line);
                if (result.Length > UnitDisplayCharacters) break;
            }
            return DisplayExcerpt(result.ToString());
        }
        if (unit.Kind == "json" && unit.Pointer is { } pointer)
        {
            if (side.Kind == MergePreviewKind.Limited) return I18n.GetString("MergeUnits_Limited");
            try
            {
                using var doc = JsonDocument.Parse(side.Text);
                var element = doc.RootElement;
                foreach (var part in pointer.Split('/').Skip(1))
                {
                    var key = part.Replace("~1","/").Replace("~0","~");
                    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key,out element))
                        return I18n.GetString("MergeUnits_Absent");
                }
                return DisplayExcerpt(element.GetRawText());
            }
            catch (JsonException) { return Describe(side); }
        }
        return side.Kind == MergePreviewKind.Limited
            ? I18n.GetString("FileCompare_Truncated") + Environment.NewLine + DisplayExcerpt(side.Text)
            : DisplayExcerpt(Contents(side));
    }

    private bool NextUnitInFile()
    {
        if (_currentUnit is null || FileOverridden) return false;
        var next = Units.SkipWhile(u => u != _currentUnit).Skip(1).FirstOrDefault(u => u.Row.Resolution is null);
        if (next is null) return false;
        CurrentUnit = next; UnitCandidateMode = false; return true;
    }
    internal Task ResolveUnitAsync(MergeResolutionChoice choice)
    {
        if (!CanChooseUnit || CurrentUnit is not { } unit || !unit.Allows(choice) || State.Session is not { } session || Operations is null) return Task.CompletedTask;
        var item = unit.Row.Conflict;
        return SaveDecisionsAsync(() => Operations.ResolveAsync([new(session.Plan.Revision,item.Id,item.InputSignature,choice)]));
    }
    internal Task ClearUnitAsync() => CanClearUnit && CurrentUnit is { } unit && Operations is { } operations
        ? SaveDecisionsAsync(() => operations.ClearAsync([unit.Row.Conflict.Id])) : Task.CompletedTask;
    internal Task RevokeFileAsync() => CanRevokeFile && SelectedChange is { } row && Operations is { } operations
        ? SaveDecisionsAsync(() => operations.ClearGroupFileAsync(row.Conflict)) : Task.CompletedTask;

    private Task<IReadOnlyList<MergeConflict>> ExpandSelectedAsync(MergeSession session,IReadOnlyList<MergeChangeItem> selected)
    {
        if (!selected.Any(c => c.IsFileGroup)) return Task.FromResult<IReadOnlyList<MergeConflict>>(selected.Select(c => c.Conflict).ToArray());
        var store = Operations!.Runtime!.MergeSessions;
        return Task.Run<IReadOnlyList<MergeConflict>>(() => selected.SelectMany(c => c.IsFileGroup
            ? store.FileUnitsFor(session,c.Conflict).Where(u => !u.Automatic).Select(u => u.Conflict)
            : [c.Conflict]).ToArray());
    }
}
