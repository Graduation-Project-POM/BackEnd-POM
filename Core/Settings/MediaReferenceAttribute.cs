namespace MIO.Core.Settings;

/// <summary>
/// Marks a response property that holds a stored image reference (Phase 5). Before the
/// response is written, MediaLinkResultFilter replaces the stored value with a short-lived
/// delivery link when the value is a registered upload bound to one of the given kinds of
/// record, and with null (or "" for non-nullable profile fields) otherwise — legacy values,
/// unknown values and anything for anonymous callers are never sent out.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class MediaReferenceAttribute(params string[] kinds) : Attribute
{
    public IReadOnlyList<string> Kinds { get; } = kinds;

    /// <summary>Value written when there is no link: null, or "" for a non-nullable string.</summary>
    public bool EmptyStringWhenMissing { get; init; }
}
