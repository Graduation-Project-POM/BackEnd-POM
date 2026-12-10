using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.API.Media;
using MIO.Infrastructure.Media;
using MIO.Core.DTOs.GalleryDtos;
using MIO.Core.Interfaces;

namespace MIO.API.Controllers
{
    [ApiController]
    [Route("[Controller]")]
    [Authorize]
    public class GalleryController(IGalleryService gallery, MediaService media, MIO.Core.Interfaces.ICurrentUserService currentUser) : ControllerBase
    {
        [HttpPost("upload-url")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> UploadMediaRequest([FromBody] CreateUploadUrlDto uploadDto)
        {
            Response.Headers.CacheControl = "no-store, private";
            return Ok(await gallery.CreateUploadLinkAsync(uploadDto));
        }

        [HttpPost("upload")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> UploadImage()
        {
            UploadReader.RejectDeclaredOversize(Request, media.Options.MaxImageBytes);
            await media.BeginUploadAsync(currentUser.UserId);
            var file = await UploadReader.ReadSingleFileAsync(Request, media.Options.MaxImageBytes);
            return Ok(await gallery.UploadImageAsync(file.Content, file.FileName, file.ContentType));
        }

        [HttpPost("upload-media")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> AddToGallery([FromBody] CreateGalleryDTO galleryDto)
        {
            var id = await gallery.AddToGalleryAsync(galleryDto);
            return Ok(new { message = "Media Uploaded Successfully", MediatId = id });
        }

        [HttpGet("{id:int}")]
        [AllowAnonymous]
        public async Task<ActionResult> GetMedia(int id)
        {
            Response.Headers.CacheControl = "no-store, private";
            var isAdministrator = User.Identity?.IsAuthenticated == true && User.IsInRole("Admin");
            return Ok(await gallery.GetAsync(id, isAdministrator));
        }

        [HttpPut("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> UpdateMedia(int id, [FromBody] UpdateGalleryDto dto) =>
            Ok(await gallery.UpdateAsync(id, dto));

        [HttpPatch("{id:int}/publication")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> SetPublication(int id, [FromBody] GalleryPublicationDto dto) =>
            Ok(await gallery.SetPublicationAsync(id, dto.IsPublished!.Value));

        [HttpDelete("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> DeleteMedia(int id) => Ok(new { ID = await gallery.DeleteAsync(id) });
    }
}
