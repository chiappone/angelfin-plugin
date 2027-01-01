using System;
using System.IO;
using System.Text;

namespace AngelFin.Plugin.Filters;

/// <summary>
/// Crash-safe atomic file writer with optional <c>.bak</c> backup.
/// Writes UTF-8 (no BOM) to a sibling temp file, flushes to disk, and
/// atomically replaces the destination path so filter JSONs are never
/// truncated or corrupted.
/// </summary>
public static class AtomicFileWriter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="targetPath"/> atomically,
    /// creating <c>&lt;targetPath&gt;.bak</c> first when <paramref name="createBackup"/>
    /// is true and the destination already exists. Returns the backup path when one
    /// was created, otherwise null.
    /// </summary>
    public static string? WriteTextAtomic(string targetPath, string content, bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string? backupPath = null;
        if (createBackup && File.Exists(fullPath))
        {
            backupPath = fullPath + ".bak";
            File.Copy(fullPath, backupPath, overwrite: true);
        }

        var tmpPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $".af-tmp-{Guid.NewGuid():N}.json");
        var bytes = Utf8NoBom.GetBytes(content);

        try
        {
            using (var stream = new FileStream(
                       tmpPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, fullPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Preserve the original failure.
            }

            throw;
        }
    }
}
