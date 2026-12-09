using MIO.Core.Entities;
using MIO.Core.Events.Students;
using MIO.Infrastructure.Services;

namespace MIO.Infrastructure.Events
{
    /// <summary>
    /// Writes the "accepted" e-mail to the outbox. Call inside the transaction that records the
    /// acceptance, then wake the dispatcher after the commit.
    /// </summary>
    public class StudentAcceptedEmailHandler
    {
        private readonly EmailOutbox _outbox;
        private readonly AppDbContext _db;
        private readonly EmailOutboxSignal _signal;

        public StudentAcceptedEmailHandler(EmailOutbox outbox, AppDbContext db, EmailOutboxSignal signal)
        {
            _outbox = outbox;
            _db = db;
            _signal = signal;
        }

        /// <summary>Wakes the dispatcher; call after the transaction has committed.</summary>
        public void Committed() => _signal.Notify();

        public async Task Handle(StudentAcceptedEvent e, int? userId = null)
        {
            _outbox.Add(EmailOutboxKind.Accepted, e.Email, userId,
                parameters: new Dictionary<string, string> { ["firstName"] = e.FirstName });
            await _db.SaveChangesAsync();
        }
    }
}
