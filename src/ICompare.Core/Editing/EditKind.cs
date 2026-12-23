namespace ICompare.Core.Editing;

/// <summary>What kind of edit was made. Consecutive edits of one kind are undone together.</summary>
public enum EditKind
{
    /// <summary>Always its own undo step, for example pasting.</summary>
    Other,
    Typing,
    DeletingBackward,
    DeletingForward,
}
