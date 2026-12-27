using InfoPanel.Persistence;

namespace InfoPanel.Plugins;

/// <summary>
/// The look at the data folder's <c>plugins/</c> while the engine runs (<see cref="PluginHostManager"/> looks every
/// <see cref="PluginOptions.WatchInterval"/>): which listed packages are gone, and which new entries have settled. A
/// change counts only once two looks in a row, at least <c>settle</c> apart by <paramref name="time"/>'s elapsed time
/// (never its wall clock, which can be set back), agree: a new entry's tree (<see cref="PluginPackages.Signature"/>) the
/// same at both, or a listed package's folder or DLL missing at both. An entry is judged once a signature; a tree with
/// more entries than a look reads is never settled, said once; a listing that fails changes nothing and is said once, as
/// is its recovery. Not thread-safe: the manager looks one at a time.
/// </summary>
internal sealed class PluginWatch(string installed, TimeSpan settle, TimeProvider time, ILogger logger)
{
    /// <param name="Signature">The tree's signature, null when it has more entries than a look reads.</param>
    /// <param name="Since">The timestamp of the first look that saw it so.</param>
    /// <param name="NameTaken">Judged and skipped only for another package's name: judged again once that package goes.</param>
    private sealed record Seen(string? Signature, long Since, bool Judged, bool NameTaken = false);

    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _missing = new(StringComparer.Ordinal);
    private bool _failing;

    /// <summary>The most entries a look lists in <c>plugins/</c>, and in a new entry's tree: start-up's.</summary>
    public int ListingEntries { get; init; } = PluginPackages.ListingEntries;

    /// <summary>What one look found: the listed packages gone, and the new entries settled, in name order.</summary>
    internal sealed record Changes(IReadOnlyList<string> Gone, IReadOnlyList<FileSystemInfo> Settled);

    private bool Settled(long since, long now) => time.GetElapsedTime(since, now) >= settle;

    /// <summary>
    /// Looks once at <c>plugins/</c> against the packages <paramref name="listed"/> now (the bundled ones are never looked
    /// for): null when it can't be listed.
    /// </summary>
    public Changes? Look(IReadOnlyCollection<PluginPackage> listed)
    {
        var now = time.GetTimestamp();
        List<FileSystemInfo> entries;
        try
        {
            entries = List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_failing)
                logger.LogWarning("The plugins folder {Folder} can't be listed, so no plugin is added or removed until it can: {Error}", installed, ex.Message);
            _failing = true;
            // What was missing, or new and not yet judged, is looked at afresh once it lists again: two looks in a row
            // agree, never two either side of a failure. A judged entry stays judged, and one over the budget stays
            // known as such (each said once).
            _missing.Clear();
            foreach (var name in _seen.Where(s => s.Value is { Judged: false, Signature: not null }).Select(s => s.Key).ToList())
                _seen.Remove(name);
            return null;
        }

        if (_failing)
            logger.LogInformation("The plugins folder {Folder} can be listed again", installed);
        _failing = false;

        var byName = new Dictionary<string, FileSystemInfo>(StringComparer.Ordinal);
        foreach (var entry in entries)
            byName.TryAdd(entry.Name, entry);

        // A listed package is gone once its folder or its DLL is missing at two looks at least `settle` apart.
        var gone = new List<string>();
        var installedNow = listed.Where(p => !p.Bundled).ToList();
        foreach (var package in installedNow)
        {
            if (IsThere(package, byName))
                _missing.Remove(package.Folder);
            else if (!_missing.TryGetValue(package.Folder, out var since))
                _missing[package.Folder] = now;
            else if (Settled(since, now))
                gone.Add(package.Folder);
        }
        foreach (var folder in _missing.Keys.Where(f => !installedNow.Any(p => p.Folder == f)).ToList())
            _missing.Remove(folder);

        // A new entry is judged once its tree is the same at two looks at least `settle` apart, and again only once it changes.
        // A folder with a bundled package's name is new here, and judged as start-up judges it (skipped: the bundled one wins).
        var names = installedNow.Select(p => p.Folder).ToHashSet(StringComparer.Ordinal);
        var settled = new List<FileSystemInfo>();
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Files are never packages; hidden and dotted folders (install leftovers, a staged copy) are never taken.
            if (names.Contains(entry.Name) || entry is not DirectoryInfo || entry.Name.StartsWith('.'))
                continue;
            candidates.Add(entry.Name);
            var signature = PluginPackages.Signature(entry, ListingEntries);
            _seen.TryGetValue(entry.Name, out var seen);
            if (signature == null)
            {
                // More entries than a look reads: a copy still under way can't be told from a finished one.
                if (seen is not { Signature: null })
                    logger.LogWarning("The plugin folder {Folder} holds more than {Count} entries, so it isn't taken while it does", entry.Name, ListingEntries);
                _seen[entry.Name] = new Seen(null, now, Judged: false);
            }
            else if (seen == null || seen.Signature != signature)
                _seen[entry.Name] = new Seen(signature, now, Judged: false);
            else if (seen.Judged && seen.NameTaken && !listed.Any(p => string.Equals(p.Folder, entry.Name, StringComparison.OrdinalIgnoreCase)))
            {
                // Skipped for a package's name that is gone now: judged again (said again only if skipped for another reason).
                _seen[entry.Name] = seen with { Judged = false, NameTaken = false };
                settled.Add(entry);
            }
            else if (!seen.Judged && Settled(seen.Since, now))
                settled.Add(entry);
        }
        foreach (var name in _seen.Keys.Where(n => !candidates.Contains(n)).ToList())
            _seen.Remove(name);

        return new Changes(gone, settled);
    }

    /// <summary>
    /// The entry <paramref name="name"/> was judged: not again until its tree changes, or it goes and comes back, or, when
    /// it was skipped only for another package's name (<paramref name="nameTaken"/>), that package goes.
    /// </summary>
    public void Judged(string name, bool nameTaken = false)
    {
        if (_seen.TryGetValue(name, out var seen))
            _seen[name] = seen with { Judged = true, NameTaken = nameTaken };
    }

    /// <summary>
    /// <c>plugins/</c>'s entries, through <see cref="RegularFile.List"/> as at start (links listed, not followed; at most
    /// <see cref="ListingEntries"/>); none when it is absent while the data folder is there.
    /// </summary>
    /// <exception cref="IOException">It can't be listed, or neither it nor the data folder can be reached.</exception>
    private List<FileSystemInfo> List()
    {
        if (RegularFile.StateOf(installed) == PathState.Absent)
        {
            // A plugins folder removed empties it; a data folder that can't be reached (a network share gone) doesn't.
            var data = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(installed));
            if (data == null || RegularFile.StateOf(data) != PathState.Folder)
                throw new IOException($"The data folder {data} can't be reached.");
            return [];
        }
        return [.. RegularFile.List(installed, new ListingBudget(ListingEntries, "The plugins folder"))];
    }

    /// <summary>Whether the package's folder and DLL are there (when that can't be told, they are taken as there: nothing is removed).</summary>
    private static bool IsThere(PluginPackage package, Dictionary<string, FileSystemInfo> entries)
    {
        if (!entries.TryGetValue(package.Folder, out var entry) || entry is not DirectoryInfo)
            return false;
        try
        {
            return RegularFile.StateOf(package.DllPath) != PathState.Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
