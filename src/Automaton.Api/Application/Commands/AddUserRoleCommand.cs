using System;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;

namespace Automaton.Api.Application.Commands
{
    public class AddUserRoleCommand
    {
        [JsonIgnore] 
        public Guid UserId { get; }

        [Required] public String RoleName { get; }

        [JsonConstructor]
        public AddUserRoleCommand(Guid userId, String roleName)
        {
            UserId = userId;
            RoleName = roleName;
        }
    }
}