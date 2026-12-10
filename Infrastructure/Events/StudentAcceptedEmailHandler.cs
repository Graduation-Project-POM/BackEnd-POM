using MIO.Core.Entities;
using MIO.Core.Events.Students;
using MIO.Infrastructure.Services;

namespace MIO.Infrastructure.Events
{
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

        public void Committed() => _signal.Notify();

        public async Task Handle(StudentAcceptedEvent e, int? userId = null)
        {
            _outbox.Add(EmailOutboxKind.Accepted, e.Email, userId,
                parameters: new Dictionary<string, string> { ["firstName"] = e.FirstName });
            await _db.SaveChangesAsync();
        }
    }
}
