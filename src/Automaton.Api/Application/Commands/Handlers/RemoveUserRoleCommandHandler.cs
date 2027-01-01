using Automaton.Api.Data;
using Automaton.Api.Services;

namespace Automaton.Api.Application.Commands.Handlers
{
    public class RemoveUserRoleCommandHandler
    {
        private readonly ApplicationDbContext dataContext;
        private readonly UsersService userManagerService;
        
        public RemoveUserRoleCommandHandler(ApplicationDbContext dataContext,UsersService userManagerService)
        {
            this.dataContext = dataContext;
            this.userManagerService = userManagerService;
        }
        
        public async Task Handle(RemoveUserRoleCommand request, CancellationToken cancellationToken)
        {
            await userManagerService.RemoveRole(request.UserId, request.RoleName);
            await dataContext.SaveChangesAsync(cancellationToken);
        }
    }
}
