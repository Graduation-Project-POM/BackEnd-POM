using MIO.Core.DTOs.GalleryDtos;

namespace MIO.Core.Interfaces
{
    public interface IGalleryService
    {
        Task<object> CreateUploadLinkAsync(CreateUploadUrlDto dto);
        Task<object> UploadImageAsync(byte[] content, string? fileName, string? contentType);
        Task<int> AddToGalleryAsync(CreateGalleryDTO dto);

        Task<object> GetAsync(int mediaId, bool callerIsAdministrator);

        Task<object> UpdateAsync(int mediaId, UpdateGalleryDto dto);
        Task<object> SetPublicationAsync(int mediaId, bool publish);

        Task<int> DeleteAsync(int mediaId);
    }
}
