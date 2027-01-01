using Newtonsoft.Json;
using System.ComponentModel.DataAnnotations;

namespace Automaton.Api.Application.Commands
{
    public class RemoveUserRoleCommand
    {
        [JsonIgnore] public Guid UserId { get; }
        [Required] public string RoleName { get; }

        public RemoveUserRoleCommand(Guid userId, string roleName)
        {
            UserId = userId;
            RoleName = roleName;
        }
    }
}