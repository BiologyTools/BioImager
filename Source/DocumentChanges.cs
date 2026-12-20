#nullable enable

using System.Runtime.CompilerServices;
using BioLib;

namespace BioImager;

[Flags]
internal enum DocumentChange { Annotations = 1, Pixels = 2, All = Annotations | Pixels }

/// <summary>Tracks the saved revision independently of the bounded Undo history.</summary>
internal static class DocumentChanges
{
    internal readonly record struct Revision(Guid Annotations, Guid Pixels);
    private sealed class State
    {
        internal Revision Current;
        internal Revision Saved;
    }

    private static readonly ConditionalWeakTable<BioImage, State> states = new();
    internal static event Action<BioImage>? Changed;

    internal static Revision Current(BioImage image)
    {
        var state = states.GetOrCreateValue(image);
        lock (state) return state.Current;
    }

    internal static bool IsDirty(BioImage image)
    {
        var state = states.GetOrCreateValue(image);
        lock (state) return state.Current != state.Saved;
    }

    internal static bool PixelsDirty(BioImage image)
    {
        var state = states.GetOrCreateValue(image);
        lock (state) return state.Current.Pixels != state.Saved.Pixels;
    }

    internal static Revision Change(BioImage image, DocumentChange kind)
    {
        var state = states.GetOrCreateValue(image);
        Revision current;
        lock (state)
            current = state.Current = new(
                (kind & DocumentChange.Annotations) != 0 ? Guid.NewGuid() : state.Current.Annotations,
                (kind & DocumentChange.Pixels) != 0 ? Guid.NewGuid() : state.Current.Pixels);
        Changed?.Invoke(image);
        return current;
    }

    internal static void Restore(BioImage image, Revision revision)
    {
        var state = states.GetOrCreateValue(image);
        lock (state) state.Current = revision;
        Changed?.Invoke(image);
    }

    internal static void MarkSaved(BioImage image, Revision written, DocumentChange kind)
    {
        var state = states.GetOrCreateValue(image);
        lock (state)
            state.Saved = new(
                (kind & DocumentChange.Annotations) != 0 ? written.Annotations : state.Saved.Annotations,
                (kind & DocumentChange.Pixels) != 0 ? written.Pixels : state.Saved.Pixels);
        Changed?.Invoke(image);
    }
}
