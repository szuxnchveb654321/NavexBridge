using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace NavexBridge;

/// <summary>
/// Offline placement catalog for the object types MappingTheRealm resolves by BaseId.
/// The packed table is generated from MappingTheRealm's own embedded mapping snapshot:
/// one line per placement, "E|O \t baseId \t territory \t x \t y \t z".
/// </summary>
internal sealed class MtrPlaceIndex
{
    public readonly record struct Placement(uint TerritoryId, Vector3 Position);

    private readonly Dictionary<uint, List<Placement>> _byId;

    private MtrPlaceIndex(Dictionary<uint, List<Placement>> byId) => _byId = byId;

    public int IdCount => _byId.Count;

    public IReadOnlyList<Placement> Get(uint baseId)
        => _byId.TryGetValue(baseId, out var list) ? list : Array.Empty<Placement>();

    /// <summary>First indexed placement in the requested territory (MappingTheRealm's first-match rule).</summary>
    public bool TryGetFirstInTerritory(uint baseId, uint territoryId, out Vector3 position)
    {
        if (_byId.TryGetValue(baseId, out var list))
        {
            foreach (var placement in list)
            {
                if (placement.TerritoryId == territoryId)
                {
                    position = placement.Position;
                    return true;
                }
            }
        }
        position = default;
        return false;
    }

    public static MtrPlaceIndex Load()
    {
        const string resourceName = "NavexBridge.mtr-index.tsv.gz";
        using var raw = typeof(MtrPlaceIndex).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded placement index '{resourceName}' is missing.");
        using var gzip = new GZipStream(raw, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16);

        var byId = new Dictionary<uint, List<Placement>>(65_536);
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            ++lineNumber;
            if (line.Length == 0)
                continue;
            var parts = line.Split('\t');
            if (parts.Length != 6 || parts[0].Length != 1)
                throw new FormatException($"Invalid placement index line {lineNumber}.");

            var baseId = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            var territory = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            var position = new Vector3(
                float.Parse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture),
                float.Parse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture),
                float.Parse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture));

            if (!byId.TryGetValue(baseId, out var list))
            {
                list = new List<Placement>(2);
                byId.Add(baseId, list);
            }
            list.Add(new Placement(territory, position));
        }

        return new MtrPlaceIndex(byId);
    }
}
