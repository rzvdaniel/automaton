namespace Automaton.Core.Models;

public static class DeployPackageLimits
{
    public const long MaximumUploadBytes = 50L * 1024 * 1024;
    /// <summary>The biggest package a Runner accepts; an install from GitHub may be this big, an upload may not.</summary>
    public const long MaximumPackageBytes = 100L * 1024 * 1024;
}
