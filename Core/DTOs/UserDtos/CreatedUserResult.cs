using MIO.Core.Entities;

namespace MIO.Core.DTOs.UserDtos
{
    public class CreatedUserResult
    {
        public required User? User { get; init; }

        public bool ActivationLinkSent { get; init; }
    }
}
