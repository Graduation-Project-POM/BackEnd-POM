using System;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
namespace MIO.Infrastructure.Services
{
    public static class Security
    {

        
        public static void CreatePasswordHash(string password, out byte[] hash, out byte[] salt)
        {
            
            var newSalt = RandomNumberGenerator.GetBytes(16);

            hash = PasswordHashGate.Hash(() => new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = newSalt,
                DegreeOfParallelism = 4,
                MemorySize = 65536,
                Iterations = 4
            }.GetBytes(32));
            salt = newSalt;
        }

        public static string GenerateRandomPassword(int length = 16)
        {
            const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            const string lower = "abcdefghijkmnopqrstuvwxyz";
            const string digits = "23456789";
            const string symbols = "!@#$%^&*-_=+?";
            const string all = upper + lower + digits + symbols;

            var chars = new char[length];
            chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
            chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
            chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
            chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
            for (var i = 4; i < length; i++)
                chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];

            for (var i = length - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (chars[i], chars[j]) = (chars[j], chars[i]);
            }

            return new string(chars);
        }

        public static bool VerifyPasswordHash(string password, byte[] storedHash, byte[] storedSalt)
        {
            var computedHash = PasswordHashGate.Hash(() => new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = storedSalt,
                DegreeOfParallelism = 4,
                MemorySize = 65536,
                Iterations = 4
            }.GetBytes(32));

            return CryptographicOperations.FixedTimeEquals(computedHash, storedHash);
        }
        
        
        public static string HashRefreshToken(string token)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            return Convert.ToBase64String(bytes);
        }
        
    }
}
