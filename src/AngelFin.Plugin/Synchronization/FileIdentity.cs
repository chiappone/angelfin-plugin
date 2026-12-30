using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AngelFin.Plugin.Synchronization;

/// <summary>
/// Local media file identity used for synchronization cache invalidation:
/// <c>path|size|mtime</c> hashed with SHA-256, or the empty string when the
/// file is unavailable. Purely local metadata — never uploaded.
/// </summary>
public static class FileIdentity
{
    /// <summary>Computes a stable identity hash for a local file path, or "" when unavailable.</summary>
    public static string Compute(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return string.Empty;
            }

            var raw = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }
}
