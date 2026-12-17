using Quasar.Models;

namespace Quasar.Services;

/// <summary>
/// The per-profile list of Workshop dependencies kept out of a profile
/// (<see cref="QuasarConfigProfile.ExcludedDependencies"/>). Removing a dependency row adds it; adding the mod
/// again by hand, or restoring it on the Mods tab, lifts it. Dependency resolution skips listed mods, so they are
/// neither added back nor reported as unresolved.
/// </summary>
public static class QuasarModDependencyExclusions
{
    public static IReadOnlySet<long> Ids(QuasarConfigProfile? profile) =>
        (profile?.ExcludedDependencies ?? []).Select(mod => mod.WorkshopId).Where(id => id > 0).ToHashSet();

    public static bool IsExcluded(QuasarConfigProfile? profile, long workshopId) =>
        profile?.ExcludedDependencies?.Any(mod => mod.WorkshopId == workshopId) == true;

    /// <summary>Removes the mod from the profile. A dependency row also goes on the exclusion list, so the next
    /// dependency check does not add it back. Returns true when it was excluded.</summary>
    public static bool Remove(QuasarConfigProfile profile, long workshopId)
    {
        var mod = profile.Mods.FirstOrDefault(mod => mod.WorkshopId == workshopId);
        if (mod is null)
            return false;

        profile.Mods.RemoveAll(item => item.WorkshopId == workshopId);
        return mod.IsDependency && Exclude(profile, mod.WorkshopId, mod.DisplayName);
    }

    /// <summary>Adds the mod to the exclusion list and drops it from the mod list. A cluster's required mod
    /// cannot be excluded.</summary>
    public static bool Exclude(QuasarConfigProfile profile, long workshopId, string? displayName)
    {
        if (workshopId <= 0 || QuasarClusterProfileRules.IsRequiredMod(profile, workshopId))
            return false;

        profile.Mods.RemoveAll(mod => mod.WorkshopId == workshopId);
        if (IsExcluded(profile, workshopId))
            return false;

        (profile.ExcludedDependencies ??= []).Add(new QuasarModSelection
        {
            WorkshopId = workshopId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? workshopId.ToString(System.Globalization.CultureInfo.InvariantCulture) : displayName.Trim(),
            IsDependency = true,
        });
        return true;
    }

    /// <summary>Lifts the exclusion. The mod returns to the profile at the next dependency check, or when it is
    /// added by hand.</summary>
    public static bool Include(QuasarConfigProfile profile, long workshopId)
    {
        if (profile.ExcludedDependencies is null)
            return false;

        var removed = profile.ExcludedDependencies.RemoveAll(mod => mod.WorkshopId == workshopId) > 0;
        if (profile.ExcludedDependencies.Count == 0)
            profile.ExcludedDependencies = null;
        return removed;
    }

    /// <summary>Drops excluded mods that reached the mod list some other way, such as a world-mod merge.
    /// Returns how many were dropped.</summary>
    public static int RemoveExcludedMods(QuasarConfigProfile profile)
    {
        var excluded = Ids(profile);
        return excluded.Count == 0 ? 0 : profile.Mods.RemoveAll(mod => excluded.Contains(mod.WorkshopId));
    }

    /// <summary>Sorted, deduplicated list with names; null when empty. A cluster's required mod is never excluded.</summary>
    public static List<QuasarModSelection>? Normalize(QuasarConfigProfile profile)
    {
        var list = (profile.ExcludedDependencies ?? [])
            .Where(mod => mod.WorkshopId > 0 && !QuasarClusterProfileRules.IsRequiredMod(profile, mod.WorkshopId))
            .DistinctBy(mod => mod.WorkshopId)
            .Select(mod => new QuasarModSelection
            {
                WorkshopId = mod.WorkshopId,
                DisplayName = string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.WorkshopId.ToString(System.Globalization.CultureInfo.InvariantCulture) : mod.DisplayName.Trim(),
                IsDependency = true,
            })
            .OrderBy(mod => mod.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mod => mod.WorkshopId)
            .ToList();
        return list.Count == 0 ? null : list;
    }
}
