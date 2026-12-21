namespace PackMan.Services;

/// <summary>
/// Limits the elevated helper to the package-manager operations PackMan itself issues. The
/// helper stays available for a whole update run, so it must not be a general-purpose way to
/// start arbitrary programs with administrator rights.
/// </summary>
internal static class ElevatedCommandPolicy
{
    private static readonly string WindowsPowerShell = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>Returns the invocation to run, or null when it is not a recognised PackMan operation.</summary>
    internal static ProcessInvocation? Authorize(ProcessInvocation invocation)
    {
        var arguments = invocation.Arguments;
        if (arguments is null || arguments.Count == 0 || string.IsNullOrWhiteSpace(invocation.FileName)) return null;

        if (invocation.FileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            // Only PackMan's own fixed scripts are accepted, always through the system copy.
            return arguments.SequenceEqual(ChocoSource.CacheCleanupArguments, StringComparer.Ordinal)
                || arguments.SequenceEqual(SourceInstaller.ChocolateyInstallArguments, StringComparer.Ordinal)
                ? invocation with { FileName = WindowsPowerShell } : null;

        if (!Path.IsPathFullyQualified(invocation.FileName)) return null;
        var allowed = Path.GetFileNameWithoutExtension(invocation.FileName).ToLowerInvariant() switch
        {
            "winget" => arguments[0] is "upgrade" or "install",
            "choco" => arguments[0] == "upgrade"
                || arguments.Take(3).SequenceEqual(["config", "get", "cacheLocation"], StringComparer.Ordinal),
            "npm" => arguments.Take(2).SequenceEqual(["install", "-g"], StringComparer.Ordinal),
            "py" => arguments.Take(4).SequenceEqual(["-3", "-m", "pip", "install"], StringComparer.Ordinal),
            var name when name.StartsWith("python", StringComparison.Ordinal) =>
                arguments.Take(3).SequenceEqual(["-m", "pip", "install"], StringComparer.Ordinal),
            "pipx" => arguments[0] == "upgrade",
            "scoop" => arguments[0] == "update",
            "dotnet" => arguments.Take(2).SequenceEqual(["tool", "update"], StringComparer.Ordinal),
            _ => false,
        };
        return allowed ? invocation : null;
    }
}
