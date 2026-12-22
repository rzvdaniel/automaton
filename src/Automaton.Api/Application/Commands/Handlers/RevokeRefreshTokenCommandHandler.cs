using Automaton.Api.Authentication;
using Automaton.Api.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Application.Commands.Handlers
{
    public class RevokeRefreshTokenCommandHandler : IRequestHandler<RevokeRefreshTokenCommand>
    {
        private readonly ApplicationDbContext dataContext;
        private readonly ILogger<RevokeRefreshTokenCommandHandler> logger;

        public RevokeRefreshTokenCommandHandler(ApplicationDbContext dataContext,
            ILogger<RevokeRefreshTokenCommandHandler> logger)
        {
            this.dataContext = dataContext;
            this.logger = logger;
        }

        public async Task Handle(RevokeRefreshTokenCommand request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Token))
            {
                return;
            }

            var refreshTokens = dataContext.Set<RefreshToken>().Where(x => x.Token == request.Token);
            if (request.UserId != Guid.Empty)
            {
                refreshTokens = refreshTokens.Where(x => x.UserId == request.UserId);
            }

            var refreshToken = await refreshTokens.SingleOrDefaultAsync(cancellationToken);

            if (refreshToken == null)
            {
                return;
            }

            // The whole sign-in: a renewal may have replaced this token since it was read.
            var (id, session) = (refreshToken.Id, refreshToken.SessionId);
            await StudioSession.EndAsync(dataContext, token => token.Id == id || (session != null && token.SessionId == session), cancellationToken);
            
            logger.Log(LogLevel.Debug, "RefreshTokenRevoked Event Published.");
        }
    }
}
