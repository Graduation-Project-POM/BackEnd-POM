using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MIO.Infrastructure.Services;

namespace MIO.API.Controllers
{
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
