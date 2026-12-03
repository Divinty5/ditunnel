using System.Text.RegularExpressions;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.ViewModels;

internal static partial class ManualProfileNames
{
    internal static string Unique(string name, IEnumerable<string> existing)
    {
        var used = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(name)) return name;
        for (var number = 2; ; number++)
            if (!used.Contains($"{name} {number}")) return $"{name} {number}";
    }

    internal static string ForProfile(ImportedProfile profile) => "Профиль " + new ServerItemViewModel(profile).Name;

    internal static ProfileLibrary Migrate(ProfileLibrary library)
    {
        var groups = library.Profiles.GroupBy(profile => profile.SourceId).ToArray();
        var used = groups.Select(group => group.First().SourceName)
            .Concat(library.EmptySubscriptions.Select(source => source.SourceName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renamed = new Dictionary<string, string>();
        foreach (var group in groups)
        {
            if (group.Key == "legacy" || group.Count() != 1) continue;
            var profile = group.Single();
            if (profile.SourceUrl is not null || !LegacyName().IsMatch(profile.SourceName)) continue;
            var name = Unique(ForProfile(profile), used);
            used.Add(name);
            renamed.Add(group.Key, name);
        }
        return renamed.Count == 0 ? library : library with
        {
            Profiles = library.Profiles.Select(profile => renamed.TryGetValue(profile.SourceId, out var name)
                ? profile with { SourceName = name } : profile).ToArray()
        };
    }

    [GeneratedRegex("^Ручной профиль(?: [0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyName();
}
