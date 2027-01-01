namespace Lanes.Core;

// Public desktop numbers match Windows. Only an ID survives a rename or reorder.
// Offset is measured from the blue ring in the overview, not the left edge of a lane.
public sealed record AgentDesktop(Guid Id, int Number, int Row, int Column, int Offset,
    int? Left, int? Right, int? Up, int? Down);

public sealed record AgentLayout(int CurrentDesktop, AgentDesktop[][] Rows)
{
    public AgentDesktop? Find(Guid id) => Rows.SelectMany(row => row).FirstOrDefault(d => d.Id == id);

    // Prefer a free neighbor in this lane. A filtered app search must still
    // count other apps when choosing a desktop.
    public Guid? EmptyDesktop(IReadOnlySet<int> occupied)
    {
        var all = Rows.SelectMany(row => row);
        var here = all.Single(d => d.Number == CurrentDesktop);
        return all.Where(d => d.Number != CurrentDesktop && !occupied.Contains(d.Number))
            .OrderBy(d => Math.Abs(d.Row - here.Row)).ThenBy(d => Math.Abs(d.Offset)).FirstOrDefault()?.Id;
    }

    public static AgentLayout Read(string saved, IReadOnlyList<Guid> system, Guid current)
    {
        if (current == Guid.Empty || !system.Contains(current) || system.Contains(Guid.Empty)
            || system.Distinct().Count() != system.Count)
            throw new InvalidDataException("Windows is changing desktops. Read the layout again.");
        var map = LaneMap.Load(saved);
        // Do not invent a row while a desktop is moving, or edit the tray app's saved map.
        if (map.Lanes == null || map.Lanes.Count == 0 ||
            map.Lanes.Any(l => l?.Desktops == null || l.Desktops.Count == 0))
            throw new InvalidDataException("Lanes has no complete layout yet.");
        var placed = map.Lanes.SelectMany(l => l.Desktops).ToArray();
        if (placed.Length != system.Count || !placed.ToHashSet().SetEquals(system))
            throw new InvalidDataException("Lanes and Windows disagree about the desktops. Refresh the layout.");
        map.Visited(current);
        var numbers = system.Select((id, i) => (id, number: i + 1)).ToDictionary(p => p.id, p => p.number);
        int? Number(Guid? id) => id is Guid g ? numbers[g] : null;
        return new(numbers[current], map.Lanes.Select((lane, r) =>
        {
            int middle = lane.Desktops.IndexOf(map.CurrentOf(r)!.Value);
            return lane.Desktops.Select((id, c) =>
                new AgentDesktop(id, numbers[id], r + 1, c + 1, c - middle,
                    Number(map.Neighbor(id, Direction.Left)), Number(map.Neighbor(id, Direction.Right)),
                    Number(map.Neighbor(id, Direction.Up)), Number(map.Neighbor(id, Direction.Down)))).ToArray();
        }).ToArray());
    }
}
