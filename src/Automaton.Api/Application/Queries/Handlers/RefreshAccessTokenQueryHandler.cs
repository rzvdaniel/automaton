using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Collections.Immutable;
using System.Security.Authentication;

namespace Automaton.Api.Application.Queries.Handlers
{
    public class RefreshAccessTokenQueryHandler : IRequestHandler<RefreshAccessTokenQuery, JsonWebToken>
    {
        private readonly ApplicationDbContext dataContext;
        private readonly IJwtService jwtService;
        private readonly UsersService userManagerService;
        private readonly ILogger<RefreshAccessTokenQueryHandler> logger;
        private readonly CompanySessionGuard? companySessions;

        public RefreshAccessTokenQueryHandler
        (
            ApplicationDbContext dataContext, 
            IJwtService jwtService,
            UsersService userManagerService, 
            ILogger<RefreshAccessTokenQueryHandler> logger,
            CompanySessionGuard? companySessions = null
        )
        {
            this.dataContext = dataContext;
            this.jwtService = jwtService;
            this.userManagerService = userManagerService;
            this.logger = logger;
            this.companySessions = companySessions;
        }

        public async Task<JsonWebToken> Handle(RefreshAccessTokenQuery request, CancellationToken cancellationToken)
        {
            var refreshToken = await dataContext
                .Set<RefreshToken>()
                .AsTracking()
                .SingleOrDefaultAsync(x => x.Token == request.Token, cancellationToken);

            if (refreshToken == null)
            {
                throw new RefreshTokenReplacedException("Refresh token not found.");
            }

            refreshToken.ValidateRefreshToken();

            var user = await userManagerService.GetUserById(refreshToken.UserId);

            if (user == null)
            {
                throw new AuthenticationException($"User: '{refreshToken.UserId}' not found.");
            }

            if (UsersService.IsDisabled(user))
            {
                throw new AuthenticationException($"User: '{user.Id}' is disabled.");
            }

            if (companySessions is not null) await companySessions.AdmitAsync(refreshToken, cancellationToken);

            var newRefreshToken = new RefreshToken(user.Id, refreshToken.SignInOrigin, request.RefreshTokenExpirationDays, refreshToken.SessionId);

            await ReplaceRefreshTokenAsync(refreshToken, newRefreshToken, user.Id, cancellationToken);

            var claims = StudioSession.ClaimsFor(user, newRefreshToken);
            var roles = (await userManagerService.GetRoles(user.Id)).ToImmutableList();
            var userName = user.UserName
                ?? throw new InvalidOperationException($"User {user.Id} has no username for token issuance.");
            var jwt = jwtService.GenerateToken(user.Id.ToString("N"), userName, roles, claims);
            jwt.RefreshToken = newRefreshToken.Token;

            logger.Log(LogLevel.Debug, "AccessTokenRefreshed Event Published.");

            return jwt;
        }

        private async Task ReplaceRefreshTokenAsync(
            RefreshToken currentToken,
            RefreshToken replacementToken,
            Guid userId,
            CancellationToken cancellationToken)
        {
            await using var transaction = await dataContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                dataContext.Entry(currentToken).State = EntityState.Deleted;
                await dataContext.Set<RefreshToken>().AddAsync(replacementToken, cancellationToken);
                await dataContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                logger.LogWarning(
                    ex,
                    "Concurrency issue refreshing token for user {UserId}. The token may have been already refreshed or revoked elsewhere.",
                    userId);
                throw new RefreshTokenReplacedException("Refresh token refresh operation failed. Please try again.", ex);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
    }
}
