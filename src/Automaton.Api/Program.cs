using Automaton.Api.Extensions;

var applicationBuilder = WebApplication.CreateBuilder(args);
var corsOrigins = applicationBuilder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
applicationBuilder.Services.AddAutomatonApiServices(applicationBuilder, corsOrigins);

var app = applicationBuilder.Build();

if (HostTwoFactorReset.TryParse(args, out var resetEmail))
    return await HostTwoFactorReset.RunAsync(app.Services, resetEmail, Console.Out, CancellationToken.None);

if (HostCompanySignInDisable.TryParse(args))
    return await HostCompanySignInDisable.RunAsync(app.Services, Console.Out, CancellationToken.None);

if (HostTwoFactorSecretCheck.TryParse(args))
    return await HostTwoFactorSecretCheck.RunAsync(app.Services, Console.Out, CancellationToken.None);

var logSuccessfulRequests = applicationBuilder.Configuration.GetValue<bool>("RequestLogging:LogSuccessfulRequests");

await app.InitializeAutomatonApiAsync();
app.UseAutomatonApiPipeline(corsOrigins, logSuccessfulRequests);

await app.RunAsync();
return 0;
