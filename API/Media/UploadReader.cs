using Microsoft.AspNetCore.Http.Features;
using MIO.Core.Settings;

namespace MIO.API.Media;

/// <summary>
/// Reads one uploaded file with the size limit applied before and while reading: a declared
/// length over the limit is refused without reading the body, the multipart reader is
/// limited, and the file itself is copied with a hard cap (covers bodies without a length).
/// </summary>
public static class UploadReader
{
    private const long MultipartOverhead = 64 * 1024;

    public sealed record UploadedFile(byte[] Content, string? FileName, string? ContentType);

    public static AppException TooLarge() =>
        new("FILE_TOO_LARGE", "The file is too large.", StatusCodes.Status413PayloadTooLarge);

    /// <summary>P5-Fix: a declared body length over the limit is refused before anything else is done.</summary>
    public static void RejectDeclaredOversize(HttpRequest request, long maxBytes)
    {
        if (request.ContentLength is long declared && declared > maxBytes + MultipartOverhead)
            throw TooLarge();
    }

    public static async Task<UploadedFile> ReadSingleFileAsync(HttpRequest request, long maxBytes)
    {
        RejectDeclaredOversize(request, maxBytes);
        if (!request.HasFormContentType ||
            !(request.ContentType ?? string.Empty).StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new AppException("FILE_REQUIRED", "Send the image as multipart/form-data in a field named \"file\".", StatusCodes.Status400BadRequest);

        // Fail closed if something already read the body with unlimited form options.
        if (request.HttpContext.Features.Get<IFormFeature>() is { Form: not null })
            throw new InvalidOperationException("The upload body was read before the size limits were applied.");

        var sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
            sizeFeature.MaxRequestBodySize = maxBytes + MultipartOverhead;

        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
        {
            MultipartBodyLengthLimit = maxBytes + MultipartOverhead,
            ValueCountLimit = 16,
            ValueLengthLimit = 4 * 1024,
            MultipartHeadersLengthLimit = 16 * 1024,
        }));

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync();
        }
        catch (InvalidDataException)
        {
            throw TooLarge();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw TooLarge();
        }

        if (form.Files.Count != 1 || form.Files[0] is not { } file || !string.Equals(file.Name, "file", StringComparison.OrdinalIgnoreCase))
            throw new AppException("FILE_REQUIRED", "Send exactly one image in a field named \"file\".", StatusCodes.Status400BadRequest);
        if (file.Length == 0)
            throw new AppException("FILE_EMPTY", "The file is empty.", StatusCodes.Status400BadRequest);
        if (file.Length > maxBytes)
            throw TooLarge();

        await using var source = file.OpenReadStream();
        using var buffer = new MemoryStream((int)Math.Min(file.Length, maxBytes));
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw TooLarge();
            buffer.Write(chunk, 0, read);
        }
        return new UploadedFile(buffer.ToArray(), file.FileName, file.ContentType);
    }
}
