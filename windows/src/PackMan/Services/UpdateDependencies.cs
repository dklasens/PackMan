namespace PackMan.Services;

/// <summary>
/// Sources run side by side, except where an installer is about to replace the runtime another
/// source is using (for example WinGet updating Node.js while npm installs a package).
/// </summary>
internal static class UpdateDependencies
{
    internal static bool MustWaitFor(SourceId dependent, IEnumerable<string> installerPackageIds)
    {
        string[] runtimes = dependent switch
        {
            SourceId.Npm => ["OpenJS.NodeJS", "CoreyButler.NVMforWindows", "Volta.Volta", "Schniz.fnm", "nodejs", "nvm"],
            SourceId.Pip or SourceId.Pipx => ["Python.", "pypa.", "python", "pipx"],
            // Visual Studio services the shared .NET SDK as part of its own installation.
            SourceId.Dotnet => ["Microsoft.DotNet.", "Microsoft.VisualStudio.", "dotnet", "visualstudio"],
            SourceId.Rustup => ["Rustlang.", "rust", "Microsoft.VisualStudio.", "visualstudio"],
            SourceId.Scoop => ["Git.Git", "git", "7zip"],
            _ => [],
        };
        return installerPackageIds.Any(id => runtimes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }
}
