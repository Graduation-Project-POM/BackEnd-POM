namespace MIO.Core.Events.Students
{
    public record StudentAcceptedEvent
    (
        int StudentId,
        string Email,
        string FirstName
    );
}
