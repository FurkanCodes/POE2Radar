using System.Globalization;
using System.Reflection;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Remembers where the Conquerors supplies of one area are. The chest itself is only in memory close to the
/// player, but the decorations of its room are there from the start: most rooms have a supplies model, and
/// the others are recognized by how their props stand around the chest (Game/SuppliesRooms.txt).
/// </summary>
public sealed class SuppliesFinder
{
    public const string ChestPath = "Metadata/Chests/Conquerors/SuppliesChest";
    public const string GameIcon = "ConquerorsEncounter";
    private const string ModelFolder = "Metadata/Terrain/Doodads/Leagues/Conquerors/Supplies/";

    /// <summary>The supplies model stands at most 21 cells from its chest.</summary>
    private const float SamePlace = 24f;
    private const float PropTolerance = 2f;
    private const uint FirstId = 0x3FF00000; // below the visuals, far above the ids the game hands out

    public sealed class Place
    {
        public required uint Id { get; init; }
        public NumVec2 Grid { get; internal set; }
        public float Height { get; internal set; }
        public bool Opened { get; internal set; }
        /// <summary>The chest entity itself was read in this pass.</summary>
        public bool ChestVisible { get; internal set; }
    }

    internal readonly record struct Prop(string Model, NumVec2 FromChest);
    internal sealed record Room(string Name, Prop[] Props)
    {
        /// <summary>Props that must be found. Some may be missing, because rooms overlap other scenery.</summary>
        public int Needed { get; } = Math.Max(5, (int)MathF.Ceiling(Props.Length * 0.8f));
    }

    internal static readonly Room[] Rooms = LoadRooms();
    private static readonly HashSet<string> RoomModels =
        new(Rooms.SelectMany(r => r.Props).Select(p => p.Model), StringComparer.OrdinalIgnoreCase);

    private readonly List<Place> _places = [];
    private readonly Dictionary<string, List<(NumVec2 Grid, float Height)>> _props = new(StringComparer.OrdinalIgnoreCase);
    private bool _propsChanged;

    public IReadOnlyList<Place> Places => _places;

    public static bool IsChest(string metadata) => metadata.StartsWith(ChestPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The area is loaded again: decorations are read anew, known places and opened chests stay.</summary>
    public void Restart()
    {
        _props.Clear();
        _propsChanged = false;
    }

    public void BeginPass()
    {
        foreach (var place in _places) place.ChestVisible = false;
    }

    public void AddDecoration(string model, NumVec2 grid, float height)
    {
        if (model.StartsWith(ModelFolder, StringComparison.OrdinalIgnoreCase))
        {
            FindOrAdd(grid, height);
            return;
        }
        if (!RoomModels.Contains(model)) return;
        if (!_props.TryGetValue(model, out var seen)) _props[model] = seen = [];
        seen.Add((grid, height));
        _propsChanged = true;
    }

    /// <summary>Record a chest that is in memory now. Returns the place it belongs to.</summary>
    public Place SeeChest(NumVec2 grid, float height, bool opened)
    {
        var place = FindOrAdd(grid, height);
        (place.Grid, place.Height, place.ChestVisible) = (grid, height, true);
        place.Opened |= opened;
        return place;
    }

    /// <summary>Look for rooms without a supplies model. Does nothing unless new props were added.</summary>
    public void MatchRooms()
    {
        if (!_propsChanged) return;
        _propsChanged = false;
        foreach (var room in Rooms)
        {
            var present = room.Props.Where(p => _props.ContainsKey(p.Model)).ToArray();
            if (present.Length < room.Needed) continue;
            // At least one of these props is there if the room is, so the rarest ones are enough to start from.
            var anchors = present.OrderBy(p => _props[p.Model].Count).Take(present.Length - room.Needed + 1).ToArray();
            for (var turn = 0; turn < 8; turn++)
                foreach (var anchor in anchors)
                    foreach (var (grid, height) in _props[anchor.Model])
                    {
                        var chest = grid - Turn(anchor.FromChest, turn);
                        if (Fits(room, present, chest, turn)) FindOrAdd(chest, height);
                    }
        }
    }

    private bool Fits(Room room, Prop[] present, NumVec2 chest, int turn)
    {
        var mayMiss = present.Length - room.Needed;
        foreach (var prop in present)
        {
            var expected = chest + Turn(prop.FromChest, turn);
            var found = false;
            foreach (var (grid, _) in _props[prop.Model])
                if (NumVec2.DistanceSquared(grid, expected) <= PropTolerance * PropTolerance) { found = true; break; }
            if (!found && --mayMiss < 0) return false;
        }
        return true;
    }

    /// <summary>The four rotations of a room and their mirror images.</summary>
    internal static NumVec2 Turn(NumVec2 v, int turn)
    {
        if (turn >= 4) v.X = -v.X;
        for (var i = turn % 4; i > 0; i--) v = new NumVec2(-v.Y, v.X);
        return v;
    }

    private Place FindOrAdd(NumVec2 grid, float height)
    {
        foreach (var known in _places)
            if (NumVec2.DistanceSquared(known.Grid, grid) <= SamePlace * SamePlace) return known;
        var place = new Place { Id = FirstId + (uint)_places.Count, Grid = grid, Height = height };
        _places.Add(place);
        return place;
    }

    private static Room[] LoadRooms()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("POE2Radar.SuppliesRooms.txt")
            ?? throw new InvalidOperationException("SuppliesRooms.txt is missing from the build.");
        using var reader = new StreamReader(stream);
        var rooms = new List<Room>();
        string? name = null;
        var props = new List<Prop>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { Finish(); name = line.Trim('[', ']'); continue; }
            var part = line.Split(' ', 3);
            props.Add(new Prop(part[2], new NumVec2(
                float.Parse(part[0], CultureInfo.InvariantCulture), float.Parse(part[1], CultureInfo.InvariantCulture))));
        }
        Finish();
        return rooms.ToArray();

        void Finish()
        {
            if (name is not null) rooms.Add(new Room(name, props.ToArray()));
            props.Clear();
        }
    }
}
