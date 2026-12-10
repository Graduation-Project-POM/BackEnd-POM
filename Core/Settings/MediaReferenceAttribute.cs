namespace MIO.Core.Settings;

[AttributeUsage(AttributeTargets.Property)]
public sealed class MediaReferenceAttribute(params string[] kinds) : Attribute
{
    public IReadOnlyList<string> Kinds { get; } = kinds;

    public bool EmptyStringWhenMissing { get; init; }
}
