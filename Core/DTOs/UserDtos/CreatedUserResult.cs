using MIO.Core.Entities;

namespace MIO.Core.DTOs.UserDtos
{
    // A newly created account. No password is ever generated for display: an account
    // created without one is sent an activation link through which its owner chooses it.
    public class CreatedUserResult
    {
        // Null only for a public registration that was answered generically without
        // creating an account (the e-mail address or phone number is already in use).
        public required User? User { get; init; }

        // True: an activation link (confirm address + choose password) was sent.
        // False: the account has a password and was sent a link to confirm the address.
        public bool ActivationLinkSent { get; init; }
    }
}
