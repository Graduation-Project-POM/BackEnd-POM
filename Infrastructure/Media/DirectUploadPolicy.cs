namespace MIO.Infrastructure.Media;

public interface IDirectUploadPolicy
{
    bool PreStorageSizeLimitEnforced { get; }
}

public sealed class PresignedPutDirectUploadPolicy : IDirectUploadPolicy
{
    public bool PreStorageSizeLimitEnforced => false;
}
