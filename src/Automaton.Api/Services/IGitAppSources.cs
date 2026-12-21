using Automaton.Api.Models;

namespace Automaton.Api.Services;

public interface IGitAppInstaller
{
    Task<AppModel> InstallAsync(CatalogInstallRequest request, CancellationToken cancellationToken);
}

public interface IGitAppUpdater
{
    Task<DeploymentOperationResponse> UpdateAsync(Guid appId, AppCatalogUpdateRequest request, CancellationToken cancellationToken);
}
