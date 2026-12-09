using System.Runtime.CompilerServices;
using RimStream.Gameplay;
using RimWorld;
using UnityEngine;
using Verse;

internal static class NativeChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Run()
    {
        int passed = 0;
        void Expect(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Console.WriteLine($"PASS {++passed}: {label}");
        }

        var wall = new ThingDef();
        var otherDef = new ThingDef();
        var bpDef = new ThingDef { entityDefToBuild = wall };
        var cell = new IntVec3(8, 0, 9);
        var replacement = new Blueprint_Build { def = bpDef, thingIDNumber = 0, Position = cell };
        var neighbors = new List<Thing> { new Blueprint_Build { def = bpDef, thingIDNumber = 41, Position = new IntVec3(7, 0, 9) }, replacement };
        Expect(ColonyOrderAuthority.FindWallBlueprint(neighbors, cell, wall, 2) == null,
            "an old blueprint ID cannot resolve a replacement on the same cell");
        Expect(ColonyOrderAuthority.FindWallBlueprint(neighbors, cell, wall, 41) == null,
            "a matching ID on a different cell is not eligible");
        Expect(ColonyOrderAuthority.FindWallBlueprint(neighbors, cell, otherDef, 0) == null,
            "a different buildable definition is not eligible");
        Expect(ReferenceEquals(ColonyOrderAuthority.FindWallBlueprint(neighbors, cell, wall, 0), replacement),
            "the exact native blueprint, including ID zero, resolves");

        var original = Event.current;
        var host = new Event { type = EventType.KeyDown, shift = true };
        try
        {
            Event.current = host;
            try
            {
                using var scope = new ColonyOrderAuthority.OrderInputScope();
                Expect(Event.current == null && !new KeyBindingDef().IsDownEvent,
                    "the host event cannot supply the remote queue key");
                throw new OperationCanceledException();
            }
            catch (OperationCanceledException) { }
            Expect(ReferenceEquals(Event.current, host) && Event.current.shift,
                "an exception restores the exact host GUI event");
        }
        finally { Event.current = original; }
        Console.WriteLine($"{passed} native component checks passed");
        return 0;
    }
}
