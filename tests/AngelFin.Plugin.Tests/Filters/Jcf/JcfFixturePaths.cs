using System;
using System.IO;

namespace AngelFin.Plugin.Tests.Filters.Jcf;

/// <summary>
/// Locates the real JCF fixtures copied into tests/AngelFin.Plugin.Tests/Fixtures/Jcf/
/// without referencing any scratch path.
/// </summary>
internal static class JcfFixturePaths
{
    public static string Resolve(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Fixtures", "Jcf", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            candidate = Path.Combine(dir.FullName, "tests", "AngelFin.Plugin.Tests", "Fixtures", "Jcf", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"JCF fixture '{fileName}' was not found walking up from {AppContext.BaseDirectory}.");
    }
}
