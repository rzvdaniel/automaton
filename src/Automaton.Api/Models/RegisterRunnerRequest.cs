namespace Automaton.Api.Models
{
    public class RegisterRunnerRequest
    {
        [System.ComponentModel.DataAnnotations.Required]
        public string Name { get; set; } = string.Empty;
    }
}
