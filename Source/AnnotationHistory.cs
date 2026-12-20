#nullable enable

using System.Runtime.CompilerServices;
using AForge;
using BioLib;

namespace BioImager;

/// <summary>Shared per-image Undo/Redo history for annotation edits and processing commands.</summary>
internal sealed class AnnotationHistory
{
    private const int Capacity = 50;
    private static readonly ConditionalWeakTable<BioImage, AnnotationHistory> histories = new();
    private readonly List<IEdit> undo = new();
    private readonly Stack<IEdit> redo = new();
    private readonly Dictionary<IEdit, (BioImage Image, DocumentChanges.Revision Before, DocumentChanges.Revision After)[]> revisions =
        new(ReferenceEqualityComparer.Instance);
    private Snapshot? before;
    private BioImage? editingImage;
    private int depth;
    private string description = "";
    private int commandDepth;

    internal static AnnotationHistory For(BioImage image) => histories.GetValue(image, _ => new());
    internal static ROI CopyAnnotation(ROI annotation)
    {
        var copy = annotation.Copy();
        var state = State.Capture(annotation);
        (state with { Roi = copy, Data = state.Data with { Mask = copy.roiMask } }).Restore();
        return copy;
    }
    internal bool IsBusy => depth > 0 || commandDepth > 0;
    internal bool CanUndo => !IsBusy && undo.Count > 0;
    internal bool CanRedo => !IsBusy && redo.Count > 0;
    internal IDisposable LockCommand()
    {
        commandDepth++;
        return new CommandLock(this);
    }
    internal string? UndoDescription => CanUndo ? undo[^1].Description : null;
    internal string? RedoDescription => CanRedo ? redo.Peek().Description : null;

    internal static IDisposable Begin(BioImage? image, string description) =>
        image == null ? new Scope(null) : For(image).BeginScope(image, description);

    private IDisposable BeginScope(BioImage image, string name)
    {
        if (depth++ == 0)
        {
            before = Snapshot.Capture(image);
            editingImage = image;
            description = name;
        }
        return new Scope(this);
    }

    private void End()
    {
        if (--depth != 0)
            return;
        var image = editingImage!;
        var after = Snapshot.Capture(image);
        var previous = before!;
        before = null;
        editingImage = null;
        if (!previous.SameAs(after))
            Add(new AnnotationEdit(description, image, previous, after));
    }

    internal void Add(IEdit edit)
    {
        foreach (var abandoned in redo)
        {
            revisions.Remove(abandoned);
            abandoned.Dispose();
        }
        redo.Clear();
        if (edit.ChangeKind != 0)
            revisions[edit] = edit.Images.Distinct().Select(image =>
            {
                var previous = DocumentChanges.Current(image);
                var current = DocumentChanges.Change(image, edit.ChangeKind);
                return (image, previous, current);
            }).ToArray();
        undo.Add(edit);
        while (undo.Count > Capacity || (undo.Count > 1 && undo.Sum(item => item.StorageBytes) > 1024L * 1024 * 1024))
        {
            revisions.Remove(undo[0]);
            undo[0].Dispose();
            undo.RemoveAt(0);
        }
    }

    internal static void RecordCommand(BioImage source, BioImage result, IEdit edit)
    {
        var history = For(source);
        if (!ReferenceEquals(source, result))
        {
            histories.Remove(result);
            histories.Add(result, history);
        }
        history.Add(edit);
    }

    internal void Clear()
    {
        foreach (var edit in undo.Concat(redo))
            edit.Dispose();
        undo.Clear();
        redo.Clear();
        revisions.Clear();
    }

    internal bool Undo()
    {
        if (!CanUndo)
            return false;
        var edit = undo[^1];
        if (!edit.Undo())
        {
            Clear();
            return false;
        }
        if (revisions.TryGetValue(edit, out var savedRevisions))
            foreach (var (image, beforeRevision, _) in savedRevisions)
                DocumentChanges.Restore(image, beforeRevision);
        undo.RemoveAt(undo.Count - 1);
        redo.Push(edit);
        return true;
    }

    internal bool Redo()
    {
        if (!CanRedo)
            return false;
        var edit = redo.Peek();
        if (!edit.Redo())
        {
            Clear();
            return false;
        }
        if (revisions.TryGetValue(edit, out var savedRevisions))
            foreach (var (image, _, afterRevision) in savedRevisions)
                DocumentChanges.Restore(image, afterRevision);
        redo.Pop();
        undo.Add(edit);
        return true;
    }

    internal interface IEdit : IDisposable
    {
        string Description { get; }
        bool Undo();
        bool Redo();
        long StorageBytes => 0;
        IReadOnlyList<BioImage> Images => Array.Empty<BioImage>();
        DocumentChange ChangeKind => 0;
    }

    private sealed class CommandLock(AnnotationHistory owner) : IDisposable
    {
        private AnnotationHistory? history = owner;
        public void Dispose()
        {
            if (history is not { } current)
                return;
            history = null;
            current.commandDepth--;
        }
    }

    private sealed class Scope(AnnotationHistory? history) : IDisposable
    {
        private AnnotationHistory? owner = history;
        public void Dispose()
        {
            var current = owner;
            owner = null;
            current?.End();
        }
    }

    private sealed record AnnotationEdit(string Description, BioImage Image, Snapshot Before, Snapshot After) : IEdit
    {
        public IReadOnlyList<BioImage> Images => [Image];
        public DocumentChange ChangeKind => DocumentChange.Annotations;
        public bool Undo() => Restore(After, Before);
        public bool Redo() => Restore(Before, After);
        private bool Restore(Snapshot expected, Snapshot replacement)
        {
            // Never overwrite changes made by code outside a history transaction.
            if (!expected.SameAs(Snapshot.Capture(Image)))
                return false;
            replacement.Restore(Image);
            return true;
        }
        public void Dispose() { }
    }

    internal sealed record Snapshot(State[] States)
    {
        internal static Snapshot Capture(BioImage image) => new(image.Annotations.Select(State.Capture).ToArray());

        internal bool SameAs(Snapshot other) => States.Length == other.States.Length &&
            States.Zip(other.States).All(pair => pair.First.SameAs(pair.Second));

        internal void Restore(BioImage image)
        {
            foreach (var state in States)
                state.Restore();
            image.Annotations.Clear();
            image.Annotations.AddRange(States.Select(state => state.Roi));
        }
    }

    // Mask pixels are immutable during annotation editing. Retain the mask and capture its
    // position rather than duplicating potentially enormous segmentation buffers per drag.
    internal sealed record Metadata(ROI.Type Type, RectangleD Bounds, ZCT Coordinate,
        ROI.CoordinateSystem Space, int Series, int Resolution, string Id, string RoiId,
        string Name, string Properties, string Text, double StrokeWidth, AForge.Color Stroke,
        AForge.Color Fill, bool Filled, bool Closed, bool SubPixel, int ShapeIndex,
        string Family, float FontSize, Cairo.FontSlant Slant, Cairo.FontWeight Weight,
        ROI.Mask? Mask, double MaskX, double MaskY, float MaskMinimum);

    internal sealed record State(ROI Roi, Metadata Data, PointD[] Points, bool Selected, int[] SelectedPoints)
    {
        internal static State Capture(ROI roi) => new(roi,
            new(roi.type, roi.BoundingBox, roi.coord, roi.CoordSpace, roi.serie, roi.Resolution,
                roi.id, roi.roiID, roi.roiName, roi.properties, roi.Text, roi.strokeWidth,
                roi.strokeColor, roi.fillColor, roi.isFilled, roi.closed, roi.subPixel,
                roi.shapeIndex, roi.family, roi.fontSize, roi.slant, roi.weight,
                roi.roiMask, roi.roiMask?.X ?? 0, roi.roiMask?.Y ?? 0, roi.roiMask?.min ?? 0),
            roi.Points.ToArray(), roi.Selected, roi.selectedPoints?.ToArray() ?? Array.Empty<int>());

        internal bool SameAs(State other) => ReferenceEquals(Roi, other.Roi) &&
            Data == other.Data && Points.SequenceEqual(other.Points);

        internal void Restore()
        {
            Roi.type = Data.Type;
            Roi.Points = Points.ToList();
            Roi.BoundingBox = Data.Bounds;
            Roi.coord = Data.Coordinate;
            Roi.CoordSpace = Data.Space;
            Roi.serie = Data.Series;
            Roi.Resolution = Data.Resolution;
            Roi.id = Data.Id;
            Roi.roiID = Data.RoiId;
            Roi.roiName = Data.Name;
            Roi.properties = Data.Properties;
            Roi.Text = Data.Text;
            Roi.strokeWidth = Data.StrokeWidth;
            Roi.strokeColor = Data.Stroke;
            Roi.fillColor = Data.Fill;
            Roi.isFilled = Data.Filled;
            Roi.closed = Data.Closed;
            Roi.subPixel = Data.SubPixel;
            Roi.shapeIndex = Data.ShapeIndex;
            Roi.family = Data.Family;
            Roi.fontSize = Data.FontSize;
            Roi.slant = Data.Slant;
            Roi.weight = Data.Weight;
            Roi.roiMask = Data.Mask!;
            if (Roi.roiMask is { } mask)
            {
                mask.X = Data.MaskX;
                mask.Y = Data.MaskY;
                mask.min = Data.MaskMinimum;
            }
            Roi.selectedPoints = new List<int>();
            Roi.Selected = Selected;
            Roi.selectedPoints = SelectedPoints.ToList();
        }
    }
}
