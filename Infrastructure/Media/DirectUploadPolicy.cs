namespace MIO.Infrastructure.Media;

/// <summary>
/// AWS-D6 (approved): direct (presigned) uploads may only be offered when the approved maximum
/// size is enforced by the storage service itself, before an oversized object can be stored.
/// A presigned PUT does not do that (it signs the key and headers, not a size range), and the
/// backend's check after the upload cannot prevent the object from being stored.
///
/// There is deliberately no configuration key for this: the only production implementation
/// answers "not enforced", so direct-upload links are never issued and pending direct uploads
/// are never completed. Enabling direct uploads requires a reviewed code change that provides a
/// mechanism with that guarantee (see the AWS-D6 evaluation) and its owner verification.
/// </summary>
public interface IDirectUploadPolicy
{
    bool PreStorageSizeLimitEnforced { get; }
}

/// <summary>The production policy: direct uploads stay unavailable (fail closed).</summary>
public sealed class PresignedPutDirectUploadPolicy : IDirectUploadPolicy
{
    public bool PreStorageSizeLimitEnforced => false;
}
