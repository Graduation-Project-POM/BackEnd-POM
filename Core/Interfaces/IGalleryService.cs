using MIO2.Core.DTOs.GalleryDtos;

namespace MIO2.Core.Interfaces
{
    public interface IGalleryService
    {
        Task<object> CreateUploadLinkAsync(CreateUploadUrlDto dto);
        Task<object> UploadImageAsync(byte[] content, string? fileName, string? contentType);
        Task<int> AddToGalleryAsync(CreateGalleryDTO dto);

        /// <summary>
        /// OD-74: administrators read every record that has not been removed; everyone else
        /// (anonymous included) reads published, non-removed records only, and gets the same
        /// 404 for anything else.
        /// </summary>
        Task<object> GetAsync(int mediaId, bool callerIsAdministrator);

        Task<object> UpdateAsync(int mediaId, UpdateGalleryDto dto);
        Task<object> SetPublicationAsync(int mediaId, bool publish);

        /// <summary>Removes the record from visibility (and unpublishes it). Nothing is deleted.</summary>
        Task<int> DeleteAsync(int mediaId);
    }
}
