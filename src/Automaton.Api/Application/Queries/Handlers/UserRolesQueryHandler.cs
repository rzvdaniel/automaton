using Automaton.Api.Application.Queries;
using Automaton.Api.Services;

namespace Automaton.Api.Application.Queries.Handlers
{
    public class UserRolesQueryHandler
    {
        private readonly UsersService _userManagerService;

        public UserRolesQueryHandler(UsersService userManagerService)
        {
            _userManagerService = userManagerService;
        }

        public Task<IEnumerable<string>> Handle(UserRolesQuery request, CancellationToken cancellationToken)
        {
            return _userManagerService.GetRoles(request.UserId);
        }
    }
}