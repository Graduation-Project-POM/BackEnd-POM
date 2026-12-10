using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MIO.Core.DTOs;
using MIO.Core.Settings;
using MIO.Core.DTOs.TrainerDtos;
using MIO.Core.DTOs.UserDtos;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;
namespace MIO.Infrastructure.Services
{
    public class TrainerServices(AppDbContext _dbContext,ICurrentUserService _currentUser, IUserService _userService) : ITrainerService
    {

        public async Task<TrainerResponseDTO?> GetTrainerByIDService(int TrainerId)
        {
                var trainer = await _dbContext.Trainers
                                              .Include(t => t.User)
                                              .FirstOrDefaultAsync(t => t.Id == TrainerId);
                

            if (trainer == null)
                throw new AppException($"Trainer with ID {TrainerId} not found"
                   , StatusCodes.Status404NotFound);

            
            // Profile viewing is open to any authenticated user (View Profile
            // feature): a student must be able to see their group's trainer.
            // OD-48, OD-54: a trainer's e-mail address and phone number go to administrators
            // and to the trainer themself — not to students and not to other trainers.
            var seesContact = _currentUser.Role == "Admin" || trainer.UserId == _currentUser.UserId;
            
            
            return new TrainerResponseDTO
            {
                Id = trainer.Id,
                Specialization = trainer.Specialization,
                IsAccepted = trainer.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = trainer.UserId,
                    FirstName = trainer.User.FirstName,
                    LastName = trainer.User.LastName,
                    Email = seesContact ? trainer.User.Email : null,
                    UserName = trainer.User.UserName,
                    PhoneNumber = seesContact ? trainer.User.PhoneNumber : null
                }
            };

        } 

        public async Task<IEnumerable<TrainerResponseDTO>> GetTrainersService()
        {
            // Profiles of accounts that are trainers now.
            var records =  await _dbContext.Trainers
                .Where(t => t.User.RoleID == Role.Trainer)
                .Include(s => s.User)
                .ToListAsync();
            return records.Select(trainer => new TrainerResponseDTO
            {
                Id = trainer.Id,
                Specialization = trainer.Specialization,
                IsAccepted = trainer.IsAccepted,
                IsActive = trainer.User.IsActive,
                BasicUser = new BasicUserDTO
                {
                    Id = trainer.UserId,
                    FirstName = trainer.User.FirstName,
                    LastName = trainer.User.LastName,
                    Email = trainer.User.Email,
                    UserName = trainer.User.UserName,
                    PhoneNumber = trainer.User.PhoneNumber,
                }
            });
        }

        // Admin approves a self-registered trainer so they can log in.
        public async Task<Trainer?> AcceptTrainerService(int id)
        {
            var trainer = await _dbContext.Trainers.FirstOrDefaultAsync(t => t.Id == id);
            if (trainer == null)
                throw new AppException($"Trainer with ID {id} not found", StatusCodes.Status404NotFound);

            trainer.IsAccepted = true;
            await _dbContext.SaveChangesAsync();
            return trainer;
        }

        public async Task<Trainer?> UpdateTrainerService(int id, UpdateTrainerDTO trainerDTO)
        {
            var existingTrainer = await _dbContext.Trainers
                                                  .Include(t => t.User)
                                                     .FirstOrDefaultAsync(t => t.Id == id);

            if (existingTrainer == null)
            {
               
                throw new AppException($"Trainer with ID {id} not found"
                   , StatusCodes.Status404NotFound);

            }

            existingTrainer.Specialization = trainerDTO.Specialization;


            _dbContext.Set<Trainer>().Update(existingTrainer);
            await _dbContext.SaveChangesAsync();

            return existingTrainer;

           

        }

        private async Task<Trainer> GetOrCreateCurrentTrainer()
        {
            var userId = _currentUser.UserId;
            var trainer = await _dbContext.Trainers
                .Include(t => t.User)
                .FirstOrDefaultAsync(t => t.UserId == userId);

            if (trainer == null)
            {
                var user = await _dbContext.Users.FindAsync(userId);
                if (user == null || user.RoleID != Role.Trainer)
                    throw new AppException("Only trainers have a trainer profile", StatusCodes.Status403Forbidden);

                // Incomplete account: not repaired silently.
                throw AccountAccess.IncompleteAccount();
            }

            return trainer;
        }

        public async Task<TrainerResponseDTO?> GetMyTrainerService()
        {
            var trainer = await GetOrCreateCurrentTrainer();
            return new TrainerResponseDTO
            {
                Id = trainer.Id,
                Specialization = trainer.Specialization,
                IsAccepted = trainer.IsAccepted,
                BasicUser = new BasicUserDTO
                {
                    Id = trainer.UserId,
                    FirstName = trainer.User.FirstName,
                    LastName = trainer.User.LastName,
                    Email = trainer.User.Email,
                    UserName = trainer.User.UserName,
                    PhoneNumber = trainer.User.PhoneNumber
                }
            };
        }

        public async Task<Trainer?> UpdateMyTrainerService(UpdateTrainerDTO trainerDTO)
        {
            var trainer = await GetOrCreateCurrentTrainer();
            trainer.Specialization = trainerDTO.Specialization;
            await _dbContext.SaveChangesAsync();
            return trainer;
        }

        public async Task<Trainer?> DeleteTrainerService(int id)
        {


            var existingTrainer = await _dbContext.Set<Trainer>().FindAsync(id);


            if (existingTrainer == null)
                throw new AppException($"Trainer with ID {id} not found"
                 , StatusCodes.Status404NotFound);


            // Delete the whole account (same rules as DELETE /User/{id}): refused with
            // ACCOUNT_HAS_HISTORY while the trainer owns groups, contests or problems, and
            // never leaves a Trainer-role user with no profile.
            await _userService.DeleteUserService(existingTrainer.UserId);

            return existingTrainer;

        }

    }
}
