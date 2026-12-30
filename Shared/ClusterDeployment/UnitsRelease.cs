namespace Quasar.ClusterDeployment;

/// <summary>Cluster releases that run world units only (cluster SE-2946) refuse a registry that still holds partitions,
/// so the update onto one converts the world first. Such a release's managed preparation builds the fresh world's
/// registry with its unit converter, which no earlier release has.</summary>
internal static class UnitsRelease
{
    internal static bool Is(string package)
    {
        string script = Path.Combine(package, "cli", "managed_deployment.py");
        return File.Exists(script) && File.ReadAllText(script).Contains("\"--convert-units\"", StringComparison.Ordinal);
    }
}
