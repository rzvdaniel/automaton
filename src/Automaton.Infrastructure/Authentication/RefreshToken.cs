using System.Security.Authentication;
using System.Security.Cryptography;
using Automaton.Api.Entities;

namespace Automaton.Api.Authentication
{
    public class RefreshToken
    {
        public Guid Id { get; private set; }
        public Guid UserId { get; private set; }

        /// <summary>The sign-in this token belongs to; it stays the same when the token is replaced. Null for tokens from before 0.2.253.</summary>
        public Guid? SessionId { get; private set; }
        public SignInOrigin SignInOrigin { get; private set; }
        public string Token { get; private set; } = string.Empty;
        public DateTime CreatedAt { get; private set; }
        public DateTime? RevokedAt { get; private set; }
        public bool Revoked => RevokedAt.HasValue;
        public bool IsAlive => DateTime.UtcNow <= Expires;

        public DateTime Expires { get; private set; }

        protected RefreshToken()
        {
        }

        public RefreshToken(Guid userId, SignInOrigin signInOrigin, long dayToExpire = 4, Guid? sessionId = null)
        {
            SignInOrigin = signInOrigin;
            Id = Guid.NewGuid();
            SessionId = sessionId ?? Guid.NewGuid();
            UserId = userId;
            CreatedAt = DateTime.UtcNow;
            Token = GenerateToken();
            Expires = DateTime.UtcNow.AddDays(dayToExpire);
        }

        public void ValidateRefreshToken()
        {
            if (Revoked)
            {
                throw new AuthenticationException($"Refresh token: '{Id}' already revoked.");
            }

            if (IsAlive == false)
            {
                throw new AuthenticationException($"Refresh token: '{Id}' is expired.");
            }
        }

        private static string GenerateToken(int size = 32)
        {
            var randomNumber = new byte[size];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(randomNumber);

            return Convert.ToBase64String(randomNumber);
        }

        public void Revoke()
        {
            if (Revoked)
            {
                throw new Exception($"Refresh token: '{Id}' was already revoked at '{RevokedAt}'.");
            }

            RevokedAt = DateTime.UtcNow;
        }
    }
}
