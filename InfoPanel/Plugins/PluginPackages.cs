using System.Text.RegularExpressions;
using InfoPanel.Persistence;

namespace InfoPanel.Plugins;

/// <summary>
/// A plugin package: a folder <c>InfoPanel.{Name}</c> holding <c>InfoPanel.{Name}.dll</c> (and optionally
/// <c>PluginInfo.ini</c>), bundled beside the engine or installed in the data folder. The engine runs one host per package.
/// </summary>
/// <param name="Folder">The folder's name, which identifies the package (compared ignoring case).</param>
/// <param name="Directory">The folder's full path.</param>
/// <param name="DllPath">The plugin DLL the host loads.</param>
/// <param name="Bundled">Whether it ships with the engine (read-only) rather than being installed by the user.</param>
public sealed record PluginPackage(string Folder, string Directory, string DllPath, bool Bundled)
{
    public PluginPackageInfo Info { get; init; } = PluginPackageInfo.Default(Folder);
}

/// <summary>Finds the plugin packages in the bundled and installed folders.</summary>
public static partial class PluginPackages
{
    /// <summary>At most this many entries are looked at in the installed folder.</summary>
    public const int ListingEntries = 10_000;

    [GeneratedRegex(@"\AInfoPanel\.[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex FolderPattern();

    /// <summary>Whether <paramref name="name"/> is a package folder's name, <c>InfoPanel.{Name}</c>.</summary>
    public static bool IsPackageName(string name) => FolderPattern().IsMatch(name);

    /// <summary>
    /// The packages in <paramref name="bundled"/> (beside the engine; may be null or absent) then in
    /// <paramref name="installed"/> (the data folder's <c>plugins/</c>, listed through <see cref="RegularFile"/>, links
    /// never followed), each in name order. A folder whose name isn't <c>InfoPanel.{Name}</c> or that has no
    /// <c>InfoPanel.{Name}.dll</c> is skipped and logged, and a panel package (with a <c>panel.json</c>) is left to the
    /// panel hosts; an installed package with a bundled one's name (ignoring case)
    /// is skipped too: the bundled one wins. A package that can't be read, or a folder that can't be listed, is skipped
    /// and logged: the others still start.
    /// </summary>
    public static IReadOnlyList<PluginPackage> Find(string? bundled, string installed, ILogger logger)
    {
        var packages = new List<PluginPackage>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (bundled != null && System.IO.Directory.Exists(bundled))
        {
            List<DirectoryInfo> dirs;
            try
            {
                dirs = [.. new DirectoryInfo(bundled).EnumerateDirectories()];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The bundled plugins folder {Folder} can't be listed, so no bundled plugin starts: {Error}", bundled, ex.Message);
                dirs = [];
            }

            foreach (var dir in dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (Package(dir, bundled: true, logger) is { } package && names.Add(package.Folder))
                    packages.Add(package);
            }
        }

        List<FileSystemInfo> entries;
        try
        {
            entries = [.. RegularFile.List(installed, new ListingBudget(ListingEntries, "The plugins folder"))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The plugins folder {Folder} can't be listed, so no installed plugin starts: {Error}", installed, ex.Message);
            return packages;
        }

        foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (Installed(entry, names, logger, out _, out _) is { } package)
                packages.Add(package);
        }

        return packages;
    }

    /// <summary>
    /// The order packages are found in, which a restart gives them: bundled before installed, then by folder name ignoring
    /// case (names are unique ignoring case).
    /// </summary>
    public static IComparer<PluginPackage> Order { get; } = Comparer<PluginPackage>.Create((a, b) =>
        a.Bundled != b.Bundled ? (a.Bundled ? -1 : 1) : StringComparer.OrdinalIgnoreCase.Compare(a.Folder, b.Folder));

    /// <summary>
    /// One entry of the installed folder, judged as start-up judges it (<see cref="Find"/>): the package it holds, else
    /// null (a file, a link, a folder that isn't a package, a panel package, a name in <paramref name="names"/>), each
    /// skip logged as at start. A package's name is added to <paramref name="names"/>. <paramref name="panel"/>: it is a
    /// panel package, left to the panel hosts. <paramref name="nameTaken"/>: it is a package, skipped only for its name in
    /// <paramref name="names"/> (another package's, ignoring case).
    /// </summary>
    internal static PluginPackage? Installed(FileSystemInfo entry, ISet<string> names, ILogger logger, out bool panel, out bool nameTaken)
    {
        panel = false;
        nameTaken = false;
        if (entry is not DirectoryInfo dir)
            return null;
        if (dir.LinkTarget != null)
        {
            logger.LogWarning("Skipped {Folder} in the plugins folder: it is a link, which the engine doesn't follow", dir.Name);
            return null;
        }

        if (Package(dir, bundled: false, logger, out panel) is not { } package)
            return null;
        if (!names.Add(package.Folder))
        {
            nameTaken = true;
            logger.LogWarning("Skipped the installed plugin {Folder}: a bundled plugin has its name", package.Folder);
            return null;
        }
        return package;
    }

    /// <summary>
    /// What a folder's tree is now, for telling whether it changed: each entry's path below <paramref name="entry"/>,
    /// kind, length and last write, links listed and not followed; a folder that can't be listed counts as such. Null
    /// when the tree has more than <paramref name="entries"/> entries: the part read can't tell a copy still under way.
    /// Only the entry's kind for a link, a file, a name that isn't a package's or a hidden one, which are never walked.
    /// Nothing is opened.
    /// </summary>
    internal static string? Signature(FileSystemInfo entry, int entries)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Add(string text) => hash.AppendData(System.Text.Encoding.UTF8.GetBytes(text + "\n"));
        static string Kind(FileSystemInfo e) => e.LinkTarget != null ? "link" : e is DirectoryInfo ? "dir" : "file";
        void Describe(FileSystemInfo e, string path)
        {
            try
            {
                var length = e is FileInfo { LinkTarget: null } f ? f.Length : 0;
                Add($"{path}|{Kind(e)}|{length}|{e.LastWriteTimeUtc.Ticks}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Add($"{path}|gone");
            }
        }

        if (entry is not DirectoryInfo dir || dir.LinkTarget != null || dir.Name.StartsWith('.') || !IsPackageName(dir.Name))
        {
            try
            {
                Add(Kind(entry));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Add("gone");
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        Describe(entry, ".");
        var budget = new ListingBudget(entries, "A plugin folder's look");
        var folders = new Queue<string>([dir.FullName]);
        try
        {
            while (folders.TryDequeue(out var folder))
            {
                try
                {
                    foreach (var e in RegularFile.List(folder, budget).OrderBy(e => e.Name, StringComparer.Ordinal))
                    {
                        var path = Path.GetRelativePath(dir.FullName, e.FullName);
                        Describe(e, path);
                        if (e is DirectoryInfo { LinkTarget: null } sub)
                            folders.Enqueue(sub.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not ListingBudgetException)
                {
                    Add($"{Path.GetRelativePath(dir.FullName, folder)}|unlisted");
                }
            }
        }
        catch (ListingBudgetException)
        {
            return null;
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static PluginPackage? Package(DirectoryInfo dir, bool bundled, ILogger logger) => Package(dir, bundled, logger, out _);

    private static PluginPackage? Package(DirectoryInfo dir, bool bundled, ILogger logger, out bool panel)
    {
        panel = false;
        // Install leftovers and hidden folders aren't packages, and aren't worth a warning.
        if (dir.Name.StartsWith('.'))
            return null;
        // A panel package (its panel.json) is the panel hosts', never a sensor plugin host's (InfoPanel.Panels.PanelPackages);
        // checked before the name, which may be dotted (InfoPanel.Panels.{Name}).
        if (InfoPanel.Panels.PanelPackages.HasManifest(dir.FullName))
        {
            panel = true;
            return null;
        }
        if (!IsPackageName(dir.Name))
        {
            logger.LogWarning("Skipped {Folder} in {Parent}: a plugin's folder is named InfoPanel.{{Name}}", dir.Name, dir.Parent?.FullName);
            return null;
        }

        var dll = Path.Combine(dir.FullName, dir.Name + ".dll");
        try
        {
            if (RegularFile.StateOf(dll) != PathState.Other || new FileInfo(dll).LinkTarget != null)
            {
                logger.LogWarning("Skipped the plugin {Folder}: it has no {Dll}", dir.Name, dir.Name + ".dll");
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Skipped the plugin {Folder}: it can't be read: {Error}", dir.Name, ex.Message);
            return null;
        }

        return new PluginPackage(dir.Name, dir.FullName, dll, bundled) { Info = PluginPackageInfo.Read(dir.FullName, dir.Name, PluginLimits.Default, logger) };
    }
}
