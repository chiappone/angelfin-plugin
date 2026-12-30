using System;
using System.IO;

namespace AngelFin.Plugin.Tests.Synchronization;

internal static class SyncFixturePaths
{
    public static string Resolve(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Fixtures", "Sync", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            candidate = Path.Combine(dir.FullName, "tests", "AngelFin.Plugin.Tests", "Fixtures", "Sync", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Sync fixture '{fileName}' was not found walking up from {AppContext.BaseDirectory}.");
    }
}
