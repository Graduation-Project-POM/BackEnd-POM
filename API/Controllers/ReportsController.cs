using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using MIO.Core.DTOs.ReportDTOs;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;

namespace MIO.API.Controllers;

/// <summary>Read-only admin reports. Authorization is enforced here, on the server, for every action.</summary>
[ApiController]
[Route("api/reports")]
[Authorize(Roles = "Admin")]
[ClientAbortedRequest]
public class ReportsController(IReportService reports, TimeProvider time) : ControllerBase
{
    /// <summary>PDF layout is the one memory-hungry export, so only two run at a time; others wait their turn.</summary>
    private static readonly SemaphoreSlim PdfSlots = new(2);

    [HttpGet("filter-options")]
    public async Task<ActionResult<ReportFilterOptionsDto>> FilterOptions(CancellationToken ct) =>
        Ok(await reports.GetFilterOptionsAsync(ct));

    [HttpGet("{section}")]
    public async Task<ActionResult<ReportDto>> Get(string section, [FromQuery] ReportFilter filter, CancellationToken ct) =>
        Ok(await reports.GetAsync(section, filter, ct));

    /// <summary>Exports the full filtered report (not just the visible page) as CSV, Excel or PDF.</summary>
    [HttpPost("{section}/export")]
    public async Task<IActionResult> Export(string section, [FromBody] ReportExportRequest request, CancellationToken ct)
    {
        ReportExporter.Validate(request);
        var slot = string.Equals(request.Format, "pdf", StringComparison.OrdinalIgnoreCase) ? PdfSlots : null;
        if (slot != null) await slot.WaitAsync(ct);
        ReportFile file;
        try
        {
            var report = await reports.GetForExportAsync(section, request.Filter ?? new ReportFilter(), ReportExporter.RowLimit(request), ct);
            file = ReportExporter.Build(report, request, time.GetUtcNow().UtcDateTime);
        }
        finally { slot?.Release(); }
        Response.Headers.CacheControl = "no-store";
        return File(file.Content, file.ContentType, file.FileName);
    }
}

/// <summary>
/// A user who switches report tab or closes the page aborts the request; the database driver then reports the cancelled
/// command as an exception. That is not a server error, so answer it quietly (499) instead of logging a 500.
/// Real failures (the client is still connected) are left to the global exception handling.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ClientAbortedRequestAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (!context.HttpContext.RequestAborted.IsCancellationRequested) return;
        context.Result = new StatusCodeResult(499);
        context.ExceptionHandled = true;
    }
}
