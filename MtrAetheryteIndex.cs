using System.Globalization;
using System.Numerics;
using System.Text;

namespace NavexBridge;

/// <summary>
/// Offline Aetheryte / city-aethernet catalog exported from MappingTheRealm's own
/// embedded mapping snapshot (the same data its router uses). Each line is
/// "id \t group \t territory \t x \t y \t z \t isMain".
///
/// MappingTheRealm's snapshot contains the aethernet shards that are not in the
/// main Aetheryte sheet placement we could safely enumerate at runtime.
/// </summary>
internal sealed class MtrAetheryteIndex
{
    public readonly record struct Node(uint Id, uint Group, uint TerritoryId, Vector3 Position, bool IsMain);

    private readonly Dictionary<uint, Node[]> _byTerritory;
    private readonly Node[] _allNodes;

    private MtrAetheryteIndex(Dictionary<uint, List<Node>> byTerritory)
    {
        _byTerritory = byTerritory.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
        _allNodes = _byTerritory.Values.SelectMany(nodes => nodes).ToArray();
    }

    public int Count => _allNodes.Length;

    public IReadOnlyList<Node> InTerritory(uint territoryId)
        => _byTerritory.TryGetValue(territoryId, out var nodes) ? nodes : Array.Empty<Node>();

    /// <summary>
    /// True for a major city / urban hub that has a city aethernet network.
    /// Those are exactly the territories with shard nodes (Group != 0).
    /// </summary>
    public bool IsCityWithAethernet(uint territoryId)
    {
        if (!_byTerritory.TryGetValue(territoryId, out var nodes))
            return false;
        foreach (var node in nodes)
        {
            if (node.Group != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Main-city aetherytes that own the given city aethernet group. District
    /// territories such as Ul'dah's Steps of Thal (131) only contain group
    /// shards; their gateway is the main aetheryte in the sibling city zone.
    /// </summary>
    public IReadOnlyList<Node> MainNodesInGroup(uint group)
        => group == 0
            ? Array.Empty<Node>()
            : _allNodes.Where(n => n.IsMain && n.Group == group)
                .OrderBy(n => n.TerritoryId)
                .ThenBy(n => n.Id)
                .ToArray();

    public static MtrAetheryteIndex Load()
    {
        const string resourceName = "NavexBridge.mtr-aetherytes.tsv";
        using var stream = typeof(MtrAetheryteIndex).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded aetheryte index '{resourceName}' is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

        var byTerritory = new Dictionary<uint, List<Node>>();
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            ++lineNumber;
            if (line.Length == 0)
                continue;
            var parts = line.Split('\t');
            if (parts.Length != 7)
                throw new FormatException($"Invalid aetheryte index line {lineNumber}.");

            var node = new Node(
                Id: uint.Parse(parts[0], CultureInfo.InvariantCulture),
                Group: uint.Parse(parts[1], CultureInfo.InvariantCulture),
                TerritoryId: uint.Parse(parts[2], CultureInfo.InvariantCulture),
                Position: new Vector3(
                    float.Parse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture),
                    float.Parse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture),
                    float.Parse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture)),
                IsMain: parts[6] == "1");

            if (!byTerritory.TryGetValue(node.TerritoryId, out var list))
            {
                list = new List<Node>();
                byTerritory.Add(node.TerritoryId, list);
            }
            list.Add(node);
        }

        return new MtrAetheryteIndex(byTerritory);
    }
}
