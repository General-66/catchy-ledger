namespace Ledger.Api;

/// <summary>
/// The paths anyone may open without an API key: the root, which sends a browser on to the docs, the docs themselves,
/// and the health check. They change nothing and name no one, so they're left out of the audit log and the rate limit.
/// </summary>
public static class PublicPaths
{
    private static readonly PathString[] DocsAndHealth = ["/health", "/openapi", "/scalar"];

    /// <summary>True for /, and for /health, /openapi and /scalar and everything under them.</summary>
    public static bool IsDocsOrHealth(PathString path) =>
        !path.HasValue || path == "/" || Array.Exists(DocsAndHealth, prefix => path.StartsWithSegments(prefix));
}