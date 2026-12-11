using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Generation.Analysis.Trickplay;

/// <summary>
/// Reads Jellyfin-generated trickplay sprite sheets directly from the data
/// directory (spec §6.2): file I/O only — no HTTP, no image decoding.
/// Actual tile geometry, interval and thumbnail count come from the trickplay
/// metadata; Jellyfin defaults (10x10 grid / 320 px tiles / 5000 ms) are never
/// assumed.
///
/// Metadata resolution order:
/// <list type="number">
/// <item>JSON sidecar file(s) in the width-variant directory. Keys are matched
/// case-insensitively and mirror Jellyfin's <c>TrickplayInfos</c> naming:
/// <c>tileWidth</c>/<c>tileHeight</c> = tiles per row / per column,
/// <c>interval</c> (or <c>intervalMs</c>) = ms per tile, <c>thumbnailCount</c>
/// = total thumbnails. Extra keys (e.g. pixel-size <c>width</c>/<c>height</c>)
/// are tolerated and ignored.</item>
/// <item>Jellyfin's own SQLite database at <c>&lt;dataPath&gt;/jellyfin.db</c>,
/// table <c>TrickplayInfos</c>, read with a minimal built-in read-only file
/// scanner (no SQLite package, no Jellyfin SDK).</item>
/// </list>
/// If neither source yields a usable interval, <see cref="Locate"/> returns
/// null rather than guessing a default.
///
/// On-disk layout handled: sheets live under
/// <c>&lt;dataPath&gt;/trickplay/&lt;itemId&gt;/&lt;variant&gt;/&lt;n&gt;.jpg</c>
/// or the sharded variant
/// <c>&lt;dataPath&gt;/trickplay/&lt;itemId[0..2]&gt;/&lt;itemId&gt;/&lt;variant&gt;/&lt;n&gt;.jpg</c>,
/// where <c>&lt;variant&gt;</c> is named <c>&lt;tileWidthPx&gt; - &lt;cols&gt;x&lt;rows&gt;</c>
/// (e.g. <c>320 - 10x10</c>) or a bare <c>&lt;tileWidthPx&gt;</c>. The
/// largest-width variant is selected. Zero-byte or missing sheets are skipped
/// gracefully by <see cref="SheetBase64"/>.
/// </summary>
public sealed class TrickplaySheetReader
{
    private const string DataUrlPrefix = "data:image/jpeg;base64,";

    /// <summary>
    /// Locates the trickplay sheet set for an item under
    /// <c>&lt;jellyfinDataPath&gt;/trickplay/</c>, picking the largest
    /// available width variant and reading its ACTUAL geometry from the
    /// metadata. Returns null when the item has no trickplay output or no
    /// trustworthy metadata (never fabricates defaults).
    /// </summary>
    public TrickplaySheetSet? Locate(string jellyfinDataPath, string itemId)
    {
        if (string.IsNullOrWhiteSpace(jellyfinDataPath) || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        var itemDir = CandidateItemDirectories(jellyfinDataPath, itemId)
            .FirstOrDefault(Directory.Exists);
        if (itemDir is null)
        {
            return null;
        }

        foreach (var variant in SelectVariantDirectories(itemDir))
        {
            if (!TryReadSidecarMetadata(variant.Dir, out var grid, out var intervalMs, out var thumbnailCount))
            {
                var rows = TrickplayMetadataDb.ReadTrickplayInfos(
                    Path.Combine(jellyfinDataPath, "jellyfin.db"));
                var row = SelectDbRow(rows, itemId, variant.WidthPx);
                if (row is null)
                {
                    continue;
                }

                intervalMs = row.Interval;
                thumbnailCount = row.ThumbnailCount;
                // The directory-name suffix describes the sheets actually on
                // disk; fall back to the DB row's grid when the name is bare.
                grid = variant.GridFromName ?? (row.TileWidth, row.TileHeight);
            }

            if (grid.Cols <= 0 || grid.Rows <= 0 || intervalMs <= 0 || thumbnailCount <= 0)
            {
                continue;
            }

            var tilesPerSheet = grid.Cols * grid.Rows;
            var sheetCount = (thumbnailCount + tilesPerSheet - 1) / tilesPerSheet;
            var sheetPaths = new string[sheetCount];
            for (var i = 0; i < sheetCount; i++)
            {
                sheetPaths[i] = Path.Combine(
                    variant.Dir, i.ToString(CultureInfo.InvariantCulture) + ".jpg");
            }

            return new TrickplaySheetSet(
                itemId, variant.Dir, grid.Cols, grid.Rows, intervalMs, thumbnailCount, sheetPaths);
        }

        return null;
    }

    /// <summary>
    /// Returns the trickplay tile windows overlapping
    /// [<c>startMs</c>, <c>endMs</c>). A tile covers
    /// [<c>t * IntervalMs</c>, <c>(t + 1) * IntervalMs</c>); its timestamp is
    /// <c>t * IntervalMs</c>. Row/column are computed from the set's ACTUAL
    /// grid geometry (global tile index → sheet → row-major position within
    /// the sheet). Pure arithmetic — no file I/O.
    /// </summary>
    public IReadOnlyList<TrickplayFrame> FramesBetween(TrickplaySheetSet set, long startMs, long endMs)
    {
        if (set is null || set.IntervalMs <= 0 || set.TileWidth <= 0 || set.TileHeight <= 0 ||
            set.ThumbnailCount <= 0 || endMs < 0 || set.SheetPaths.Count == 0)
        {
            return Array.Empty<TrickplayFrame>();
        }

        var tilesPerSheet = (long)set.TileWidth * set.TileHeight;
        var first = Math.Max(0, startMs / set.IntervalMs);
        // Last tile whose window starts at or before endMs - 1 (strict overlap).
        var last = Math.Min((endMs - 1) / set.IntervalMs, (long)set.ThumbnailCount - 1);
        if (first > last)
        {
            return Array.Empty<TrickplayFrame>();
        }

        var frames = new List<TrickplayFrame>();
        for (var t = first; t <= last; t++)
        {
            var sheet = (int)(t / tilesPerSheet);
            if (sheet >= set.SheetPaths.Count)
            {
                break;
            }

            var within = (int)(t % tilesPerSheet);
            frames.Add(new TrickplayFrame(
                t * set.IntervalMs,
                set.SheetPaths[sheet],
                checked((int)t),
                within / set.TileWidth,
                within % set.TileWidth));
        }

        return frames;
    }

    /// <summary>
    /// Returns the sheet JPEG as a <c>data:image/jpeg;base64,</c> URL payload
    /// for the vision model. Missing, zero-byte or unreadable sheets — and
    /// out-of-range indices — return the empty string (graceful skip).
    /// </summary>
    public string SheetBase64(TrickplaySheetSet set, int sheetIndex)
    {
        if (set is null || sheetIndex < 0 || sheetIndex >= set.SheetPaths.Count)
        {
            return string.Empty;
        }

        try
        {
            var info = new FileInfo(set.SheetPaths[sheetIndex]);
            if (!info.Exists || info.Length == 0)
            {
                return string.Empty;
            }

            return DataUrlPrefix + Convert.ToBase64String(File.ReadAllBytes(info.FullName));
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static IEnumerable<string> CandidateItemDirectories(string dataPath, string itemId)
    {
        var root = Path.Combine(dataPath, "trickplay");
        // Also tolerate a dataPath that already points at the trickplay root.
        var roots = new[] { root, dataPath };
        foreach (var id in ItemIdForms(itemId))
        {
            foreach (var r in roots)
            {
                yield return Path.Combine(r, id);
                if (id.Length >= 2)
                {
                    yield return Path.Combine(r, id.Substring(0, 2), id);
                }
            }
        }
    }

    /// <summary>
    /// Jellyfin writes trickplay directories using the item's DASHED lowercase
    /// GUID (<c>8af07202-9ec9-ad15-…</c>), while a job's item id (and the
    /// <c>TrickplayInfos.ItemId</c> column) may arrive undashed or with a
    /// different casing — found live 2026-12-11: undashed job id vs dashed
    /// on-disk directory made <see cref="Locate"/> return null and
    /// vision-confirm skip ("No trickplay sheets"). Yield every equivalent
    /// form, raw first.
    /// </summary>
    internal static IEnumerable<string> ItemIdForms(string itemId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { itemId };
        yield return itemId;

        var undashed = itemId.Replace("-", string.Empty, StringComparison.Ordinal);
        if (undashed.Length != 32 || !undashed.All(Uri.IsHexDigit))
        {
            yield break;
        }

        if (seen.Add(undashed))
        {
            yield return undashed;
        }

        var dashed = string.Create(36, undashed, (span, src) =>
        {
            src.AsSpan(0, 8).CopyTo(span);
            src.AsSpan(8, 4).CopyTo(span.Slice(9));
            src.AsSpan(12, 4).CopyTo(span.Slice(14));
            src.AsSpan(16, 4).CopyTo(span.Slice(19));
            src.AsSpan(20, 12).CopyTo(span.Slice(24));
            span[8] = '-';
            span[13] = '-';
            span[18] = '-';
            span[23] = '-';
        });

        // Case matters on disk (dirs are lowercase dashed) and in the DB
        // (uppercase dashed) — yield every casing variant.
        foreach (var form in new[] { undashed, dashed, dashed.ToLowerInvariant(), undashed.ToLowerInvariant() })
        {
            if (seen.Add(form))
            {
                yield return form;
            }
        }
    }

    private static List<(string Dir, int WidthPx, (int Cols, int Rows)? GridFromName)>
        SelectVariantDirectories(string itemDir)
    {
        var variants = new List<(string, int, (int, int)?)>();
        foreach (var dir in Directory.EnumerateDirectories(itemDir))
        {
            var parsed = ParseVariantName(Path.GetFileName(dir));
            if (parsed is not null)
            {
                variants.Add((dir, parsed.Value.Width, parsed.Value.Grid));
            }
        }

        variants.Sort((a, b) => b.Item2.CompareTo(a.Item2)); // largest width first
        return variants;
    }

    private static (int Width, (int Cols, int Rows)? Grid)? ParseVariantName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        var widthPart = dash > 0 ? name.Substring(0, dash).Trim() : name.Trim();
        if (widthPart.Length == 0 || widthPart.Any(c => !char.IsDigit(c)))
        {
            return null;
        }

        var width = int.Parse(widthPart, CultureInfo.InvariantCulture);
        (int, int)? grid = null;
        if (dash > 0)
        {
            var suffix = name.Substring(dash + 3).Trim();
            var x = suffix.IndexOf('x');
            if (x > 0 && int.TryParse(suffix.Substring(0, x).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var cols) &&
                int.TryParse(suffix.Substring(x + 1).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var rows))
            {
                grid = (cols, rows);
            }
        }

        return (width, grid);
    }

    private static bool TryReadSidecarMetadata(
        string variantDir, out (int Cols, int Rows) grid, out int intervalMs, out int thumbnailCount)
    {
        grid = default;
        intervalMs = 0;
        thumbnailCount = 0;

        string[] sidecars;
        try
        {
            sidecars = Directory.GetFiles(variantDir, "*.json");
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        foreach (var sidecar in sidecars.OrderBy(p => p, StringComparer.Ordinal))
        {
            string json;
            try
            {
                json = File.ReadAllText(sidecar);
            }
            catch (IOException)
            {
                continue;
            }

            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(json);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetInt(root, "tileWidth", out var cols) ||
                !TryGetInt(root, "tileHeight", out var rows))
            {
                continue;
            }

            if (!TryGetInt(root, "interval", out var interval) &&
                !TryGetInt(root, "intervalMs", out interval))
            {
                continue;
            }

            if (!TryGetInt(root, "thumbnailCount", out var count))
            {
                continue;
            }

            grid = (cols, rows);
            intervalMs = interval;
            thumbnailCount = count;
            return true;
        }

        return false;
    }

    private static bool TryGetInt(JsonElement obj, string name, out int value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Number &&
                property.Value.TryGetInt32(out value))
            {
                return true;
            }

            if (property.Value.ValueKind == JsonValueKind.String &&
                int.TryParse(property.Value.GetString(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            value = 0;
            return false;
        }

        value = 0;
        return false;
    }

    private static TrickplayInfoRow? SelectDbRow(
        IReadOnlyList<TrickplayInfoRow> rows, string itemId, int variantWidthPx)
    {
        // TrickplayInfos.ItemId is a dashed uppercase GUID while job item ids
        // may be undashed — compare on the dash-stripped form (live finding).
        static string Norm(string id) => id.Replace("-", string.Empty, StringComparison.Ordinal);
        var wanted = Norm(itemId);
        TrickplayInfoRow? best = null;
        foreach (var row in rows)
        {
            if (!string.Equals(Norm(row.ItemId), wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (variantWidthPx > 0 && row.Width == variantWidthPx)
            {
                return row; // exact width match wins outright
            }

            if (best is null || row.Width > best.Width)
            {
                best = row;
            }
        }

        return best;
    }
}

/// <summary>One row of Jellyfin's <c>TrickplayInfos</c> table.</summary>
internal sealed record TrickplayInfoRow(
    string ItemId, int Width, int Height, int TileWidth, int TileHeight,
    int ThumbnailCount, int Interval);

/// <summary>
/// Minimal read-only scanner for Jellyfin's <c>TrickplayInfos</c> table in
/// <c>jellyfin.db</c>. Implements just enough of the SQLite file format
/// (header, table b-tree walk, record/serial-type decode, overflow pages) to
/// read one table without a SQLite package or any locking — any failure
/// yields an empty result rather than an exception.
/// </summary>
internal static class TrickplayMetadataDb
{
    public static IReadOnlyList<TrickplayInfoRow> ReadTrickplayInfos(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return Array.Empty<TrickplayInfoRow>();
        }

        try
        {
            using var stream = new FileStream(
                dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var reader = new SqliteFile(stream);
            var root = reader.FindTableRootPage("TrickplayInfos");
            if (root <= 0)
            {
                return Array.Empty<TrickplayInfoRow>();
            }

            var rows = new List<TrickplayInfoRow>();
            foreach (var record in reader.EnumerateTableRecords(root))
            {
                if (TryParseRow(record, out var row))
                {
                    rows.Add(row);
                }
            }

            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentOutOfRangeException or InvalidOperationException)
        {
            return Array.Empty<TrickplayInfoRow>();
        }
    }

    private static bool TryParseRow(IReadOnlyList<SqliteValue> record, out TrickplayInfoRow row)
    {
        row = null!;
        if (record.Count < 7 ||
            !record[0].TryGetText(out var itemId) ||
            !record[1].TryGetInt(out var width) ||
            !record[2].TryGetInt(out var height) ||
            !record[3].TryGetInt(out var tileWidth) ||
            !record[4].TryGetInt(out var tileHeight) ||
            !record[5].TryGetInt(out var thumbnailCount) ||
            !record[6].TryGetInt(out var interval))
        {
            return false;
        }

        row = new TrickplayInfoRow(
            itemId, checked((int)width), checked((int)height), checked((int)tileWidth),
            checked((int)tileHeight), checked((int)thumbnailCount), checked((int)interval));
        return true;
    }
}

/// <summary>A decoded SQLite column value (only the kinds TrickplayInfos needs).</summary>
internal readonly struct SqliteValue
{
    public enum Kind : byte { Null = 0, Integer = 1, Real = 2, Text = 3, Blob = 4 }

    private SqliteValue(Kind kind, long intValue, double realValue, string text, byte[] blob)
    {
        ValueKind = kind;
        Int = intValue;
        Real = realValue;
        Text = text;
        Blob = blob;
    }

    public Kind ValueKind { get; }
    public long Int { get; }
    public double Real { get; }
    public string Text { get; }
    public byte[] Blob { get; }

    public static readonly SqliteValue Null = new(Kind.Null, 0, 0, string.Empty, Array.Empty<byte>());
    public static SqliteValue Integer(long v) => new(Kind.Integer, v, 0, string.Empty, Array.Empty<byte>());
    public static SqliteValue RealNumber(double v) => new(Kind.Real, 0, v, string.Empty, Array.Empty<byte>());
    public static SqliteValue TextValue(string v) => new(Kind.Text, 0, 0, v, Array.Empty<byte>());
    public static SqliteValue BlobValue(byte[] v) => new(Kind.Blob, 0, 0, string.Empty, v);

    public bool TryGetInt(out long value)
    {
        if (ValueKind == Kind.Integer)
        {
            value = Int;
            return true;
        }

        value = 0;
        return false;
    }

    public bool TryGetText(out string value)
    {
        if (ValueKind == Kind.Text)
        {
            value = Text;
            return true;
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>Read-only access to the pages of a SQLite database file.</summary>
internal sealed class SqliteFile : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _pageSize;
    private readonly int _usableSize;
    private readonly HashSet<long> _visited = new();

    public SqliteFile(FileStream stream)
    {
        _stream = stream;
        Span<byte> header = stackalloc byte[100];
        stream.Seek(0, SeekOrigin.Begin);
        var read = stream.Read(header);
        if (read < 100 || !header.StartsWith("SQLite format 3\0"u8))
        {
            throw new InvalidOperationException("Not a SQLite 3 database file.");
        }

        var rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
        _pageSize = rawPageSize == 1 ? 65536 : rawPageSize;
        if (_pageSize < 512 || _pageSize > 65536 || (_pageSize & (_pageSize - 1)) != 0)
        {
            throw new InvalidOperationException("Invalid SQLite page size.");
        }

        _usableSize = _pageSize - header[20];
        if (_usableSize < 480)
        {
            throw new InvalidOperationException("Invalid SQLite usable page size.");
        }
    }

    public void Dispose() => _stream.Dispose();

    private byte[] ReadPage(long pageNumber)
    {
        if (pageNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        }

        var page = new byte[_pageSize];
        _stream.Seek((pageNumber - 1) * _pageSize, SeekOrigin.Begin);
        var offset = 0;
        while (offset < _pageSize)
        {
            var read = _stream.Read(page, offset, _pageSize - offset);
            if (read <= 0)
            {
                throw new InvalidOperationException("Unexpected end of database file.");
            }

            offset += read;
        }

        return page;
    }

    /// <summary>Walks sqlite_master (rooted at page 1) to find a table's root page.</summary>
    public long FindTableRootPage(string tableName)
    {
        foreach (var record in EnumerateTableRecords(1))
        {
            if (record.Count >= 4 &&
                record[0].TryGetText(out var type) &&
                type.Equals("table", StringComparison.OrdinalIgnoreCase) &&
                record[1].TryGetText(out var name) &&
                name.Equals(tableName, StringComparison.OrdinalIgnoreCase) &&
                record[3].TryGetInt(out var rootPage))
            {
                return rootPage;
            }
        }

        return 0;
    }

    /// <summary>
    /// Depth-first walk of a table b-tree yielding each row's decoded record
    /// values. Guards against cyclic page references.
    /// </summary>
    public IEnumerable<IReadOnlyList<SqliteValue>> EnumerateTableRecords(long rootPage)
    {
        _visited.Clear();
        var stack = new Stack<long>();
        stack.Push(rootPage);
        while (stack.Count > 0)
        {
            var pageNumber = stack.Pop();
            if (pageNumber < 1 || !_visited.Add(pageNumber))
            {
                continue;
            }

            var page = ReadPage(pageNumber);
            var headerOffset = pageNumber == 1 ? 100 : 0;
            var pageType = page[headerOffset];
            var cellCount = BinaryPrimitives.ReadUInt16BigEndian(page[(headerOffset + 3)..(headerOffset + 5)]);
            var pointerArrayStart = headerOffset + (pageType == 0x05 || pageType == 0x02 ? 12 : 8);

            if (pageType == 0x05) // interior table page
            {
                // Push children so the LEFTMOST subtree pops first (stack is
                // LIFO) and the rightmost pointer is visited last — otherwise
                // rows come back in reverse rowid order.
                stack.Push(BinaryPrimitives.ReadUInt32BigEndian(
                    page[(headerOffset + 8)..(headerOffset + 12)])); // rightmost pointer
                for (var i = cellCount - 1; i >= 0; i--)
                {
                    var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(
                        page[(pointerArrayStart + (2 * i))..(pointerArrayStart + (2 * i) + 2)]);
                    if (cellOffset + 4 <= _pageSize)
                    {
                        stack.Push(BinaryPrimitives.ReadUInt32BigEndian(page[cellOffset..(cellOffset + 4)]));
                    }
                }
            }
            else if (pageType == 0x0D) // leaf table page
            {
                for (var i = 0; i < cellCount; i++)
                {
                    var cellOffset = BinaryPrimitives.ReadUInt16BigEndian(
                        page[(pointerArrayStart + (2 * i))..(pointerArrayStart + (2 * i) + 2)]);
                    if (cellOffset >= _pageSize)
                    {
                        continue;
                    }

                    var payload = ReadCellPayload(page, cellOffset);
                    if (payload is not null)
                    {
                        var record = DecodeRecord(payload);
                        if (record is not null)
                        {
                            yield return record;
                        }
                    }
                }
            }
            // Other page types (index/overflow/freelist) are not part of a
            // table b-tree walk; ignore them.
        }
    }

    /// <summary>Reads a table-leaf cell's payload, following overflow pages when needed.</summary>
    private byte[]? ReadCellPayload(byte[] page, int cellOffset)
    {
        var offset = cellOffset;
        if (!TryReadVarint(page, ref offset, out var payloadLen))
        {
            return null;
        }

        if (!TryReadVarint(page, ref offset, out var rowId) || rowId > ulong.MaxValue / 2)
        {
            return null;
        }

        var payloadSize = checked((int)payloadLen);
        if (payloadSize < 0)
        {
            return null;
        }

        var maxLocal = _usableSize - 35;
        if (payloadSize <= maxLocal)
        {
            if (offset + payloadSize > _pageSize)
            {
                return null;
            }

            return page[offset..(offset + payloadSize)];
        }

        var minLocal = (((_usableSize - 12) * 32) / 255) - 23;
        var k = minLocal + (int)((payloadSize - minLocal) % (_usableSize - 4));
        var localSize = k <= maxLocal ? k : minLocal;
        if (offset + localSize + 4 > _pageSize)
        {
            return null;
        }

        var payload = new byte[payloadSize];
        Buffer.BlockCopy(page, offset, payload, 0, localSize);
        var filled = localSize;
        var nextPage = BinaryPrimitives.ReadUInt32BigEndian(page[(offset + localSize)..(offset + localSize + 4)]);
        var guard = 0;
        while (nextPage != 0 && filled < payloadSize)
        {
            if (++guard > 1_000_000 || !_visited.Add(nextPage + 1_000_000_000L))
            {
                return null; // overflow-chain cycle or absurd length
            }

            var overflow = ReadPage(nextPage);
            nextPage = BinaryPrimitives.ReadUInt32BigEndian(overflow[0..4]);
            var chunk = Math.Min(_usableSize - 4, payloadSize - filled);
            Buffer.BlockCopy(overflow, 4, payload, filled, chunk);
            filled += chunk;
        }

        return filled == payloadSize ? payload : null;
    }

    private static bool TryReadVarint(byte[] buffer, ref int offset, out ulong value)
    {
        value = 0;
        if (offset >= buffer.Length)
        {
            return false;
        }

        for (var i = 0; i < 8 && offset < buffer.Length; i++)
        {
            var b = buffer[offset++];
            value = (value << 7) | (byte)(b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        if (offset >= buffer.Length)
        {
            return false;
        }

        value = (value << 8) | buffer[offset++];
        return true;
    }

    private static IReadOnlyList<SqliteValue>? DecodeRecord(byte[] payload)
    {
        var offset = 0;
        if (!TryReadVarint(payload, ref offset, out var headerLen) ||
            headerLen > (ulong)payload.Length)
        {
            return null;
        }

        var headerEnd = (int)headerLen;
        var serials = new List<ulong>();
        while (offset < headerEnd)
        {
            if (!TryReadVarint(payload, ref offset, out var serial))
            {
                return null;
            }

            serials.Add(serial);
        }

        var bodyOffset = headerEnd;
        var values = new SqliteValue[serials.Count];
        for (var i = 0; i < serials.Count; i++)
        {
            var serial = serials[i];
            switch (serial)
            {
                case 0:
                    values[i] = SqliteValue.Null;
                    break;
                case 1 or 2 or 3 or 4 or 5 or 6:
                {
                    var size = serial switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, _ => 8 };
                    if (bodyOffset + size > payload.Length)
                    {
                        return null;
                    }

                    values[i] = SqliteValue.Integer(SignExtend(payload, bodyOffset, size));
                    bodyOffset += size;
                    break;
                }
                case 7:
                    if (bodyOffset + 8 > payload.Length)
                    {
                        return null;
                    }

                    values[i] = SqliteValue.RealNumber(
                        BitConverter.Int64BitsToDouble(
                            BinaryPrimitives.ReadInt64BigEndian(payload[bodyOffset..(bodyOffset + 8)])));
                    bodyOffset += 8;
                    break;
                case 8:
                    values[i] = SqliteValue.Integer(0);
                    break;
                case 9:
                    values[i] = SqliteValue.Integer(1);
                    break;
                case >= 12:
                {
                    var size = (int)((serial - 12) / 2);
                    if (bodyOffset + size > payload.Length)
                    {
                        return null;
                    }

                    var bytes = new byte[size];
                    Buffer.BlockCopy(payload, bodyOffset, bytes, 0, size);
                    values[i] = (serial & 1) == 1
                        ? SqliteValue.TextValue(Encoding.UTF8.GetString(bytes))
                        : SqliteValue.BlobValue(bytes);
                    bodyOffset += size;
                    break;
                }
                default:
                    return null; // serial types 10/11 are reserved
            }
        }

        return values;
    }

    private static long SignExtend(byte[] payload, int offset, int size)
    {
        ulong v = 0;
        for (var i = 0; i < size; i++)
        {
            v = (v << 8) | payload[offset + i];
        }

        var shift = 64 - (8 * size);
        return (long)(v << shift) >> shift;
    }
}
