using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Infrastructure.Services;

namespace MIO.API.Controllers
{
    /// <summary>
    /// Delivery status of the e-mail outbox for administrators: counts per state, the age of the
    /// oldest waiting message, and the failure reasons of the last 24 hours (category and status
    /// code only). No address, content, token or provider key is ever returned.
    /// </summary>
    [ApiController]
    [Route("Admin/email-outbox")]
    [Authorize(Roles = "Admin")]
    public class EmailOutboxController(EmailOutboxProcessor outbox) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<EmailOutboxSummary>> Summary()
        {
            Response.Headers.CacheControl = "no-store, private";
            return Ok(await outbox.SummaryAsync());
        }
    }
}
