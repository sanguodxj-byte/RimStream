using System.Collections;
using System.Reflection;
using RimCoop.Core;
using UnityEngine;
using Verse;
using static RimCoop.Sync.MapVisualFrame;

namespace RimCoop.Sync;

// Only the VFX player is bound. Never create a SpellRun, invoke a job or copy
// scheduled delegates. All names used for reflection are local constants.
internal sealed class ManaVisualAdapter : MapVisualAdapter
{
    private const int MaxCuts = 16;
    private const byte Standing = 1, Quiet = 2, Silent = 4, Tinted = 8;
    internal override bool OwnsUpdate => false;
    internal override bool OwnsOnGui => false;
    private readonly FieldInfo def, id, position, state, start, anchor, offset, dead, over, unpaused,
        standing, quiet, silent, tinted, tintA, tintB, fade, fadeRate, lead, rate, nextShake, nextSound, cuts;
    private readonly FieldInfo seed, level, angle, scale, dx, dz, duration, bendX, bendZ, age, release;
    private readonly FieldInfo disc, x, z, nx, nz, radius;
    private readonly MethodInfo add;
    private readonly Func<string, Def?> resolve;

    internal ManaVisualAdapter(Type type, Func<string, Def?>? lookup = null)
        : base(1, 1, type, "instances")
    {
        FieldInfo Instance<T>(string name) => Field(Element, name, typeof(T));
        id = Instance<int>("id");
        def = Field(Element, "def");
        if (!typeof(Def).IsAssignableFrom(def.FieldType)) throw new InvalidOperationException("Expected VfxDef");
        resolve = lookup ?? (name => GenDefDatabase.GetDefSilentFail(def.FieldType, name));
        position = Instance<Vector3>("pos");
        start = Instance<int>("startTick");
        anchor = Instance<Thing>("attachedTo");
        offset = Instance<Vector3>("offset");
        dead = Instance<bool>("dead");
        over = Instance<bool>("over");
        unpaused = Instance<bool>("unpaused");
        standing = Instance<bool>("standing");
        quiet = Instance<bool>("quiet");
        silent = Instance<bool>("silent");
        tinted = Instance<bool>("tinted");
        tintA = Instance<Color>("tintA");
        tintB = Instance<Color>("tintB");
        fade = Instance<float>("fade");
        fadeRate = Instance<float>("fadeRate");
        lead = Instance<double>("lead");
        rate = Instance<double>("rate");
        nextShake = Instance<int>("nextShake");
        nextSound = Instance<int>("nextSound");
        state = Field(Element, "state");
        FieldInfo Scalar(string name) => Field(state.FieldType, name, typeof(double));
        seed = Field(state.FieldType, "seed", typeof(uint));
        level = Field(state.FieldType, "level", typeof(int));
        angle = Scalar("rot");
        scale = Scalar("scale");
        dx = Scalar("travelX");
        dz = Scalar("travelY");
        duration = Scalar("travelTime");
        bendX = Scalar("bendX");
        bendZ = Scalar("bendY");
        age = Scalar("age");
        release = Scalar("release");
        cuts = Field(Element, "cuts");
        var cut = cuts.FieldType.GetGenericArguments().Single();
        disc = Field(cut, "disc", typeof(bool));
        x = Field(cut, "x", typeof(float));
        z = Field(cut, "z", typeof(float));
        nx = Field(cut, "nx", typeof(float));
        nz = Field(cut, "nz", typeof(float));
        radius = Field(cut, "r", typeof(float));
        add = Method(type, "Add", [def.FieldType, typeof(Vector3), typeof(float), typeof(float), typeof(Vector3), typeof(float),
                   typeof(uint), typeof(int), typeof(Vector3)]);
    }

    private bool Active(object item) =>
        dead.GetValue(item) is false && over.GetValue(item) is false && unpaused.GetValue(item) is false;

    protected override bool Write(BinaryWriter w, object item)
    {
        // An unpaused circle belongs to the local targeting cursor, not a cast.
        if (!Active(item) || def.GetValue(item) is not Def { defName: { Length: > 0 } name }) return false;
        object s = state.GetValue(item)!;
        w.Write((int)id.GetValue(item)!);
        WriteName(w, name);
        w.Write((int)start.GetValue(item)!);
        w.Write((uint)seed.GetValue(s)!);
        w.Write((int)level.GetValue(s)!);
        w.Write((anchor.GetValue(item) as Thing)?.thingIDNumber ?? -1);
        WriteVector(w, (Vector3)position.GetValue(item)!);
        WriteVector(w, (Vector3)offset.GetValue(item)!);
        void Scalar(FieldInfo field) => w.Write((float)(double)field.GetValue(s)!);
        Scalar(angle); Scalar(scale); Scalar(dx); Scalar(dz); Scalar(duration); Scalar(bendX); Scalar(bendZ);
        w.Write((double)lead.GetValue(item)!);
        w.Write((double)rate.GetValue(item)!);
        w.Write((double)release.GetValue(s)!);
        w.Write((float)fade.GetValue(item)!);
        w.Write((float)fadeRate.GetValue(item)!);
        w.Write((int)nextShake.GetValue(item)!);
        bool tint = tinted.GetValue(item) is true;
        w.Write((byte)((standing.GetValue(item) is true ? Standing : 0) | (quiet.GetValue(item) is true ? Quiet : 0) |
            (silent.GetValue(item) is true ? Silent : 0) | (tint ? Tinted : 0)));
        if (tint)
        {
            WriteColor(w, (Color)tintA.GetValue(item)!);
            WriteColor(w, (Color)tintB.GetValue(item)!);
        }
        var list = cuts.GetValue(item) as IList;
        int count = Math.Min(MaxCuts, list?.Count ?? 0);
        w.Write((byte)count);
        for (int i = 0; i < count; i++)
        {
            var c = list![i]!;
            w.Write((bool)disc.GetValue(c)!);
            w.Write((float)x.GetValue(c)!); w.Write((float)z.GetValue(c)!);
            w.Write((float)nx.GetValue(c)!); w.Write((float)nz.GetValue(c)!); w.Write((float)radius.GetValue(c)!);
        }
        return true;
    }

    private sealed record Sample(int Id, string Name, int Start, uint Seed, int Level, int Anchor, Vector3 Position,
        Vector3 Offset, float Angle, float Scale, Vector3 Travel, float Duration, Vector3 Bend, double Lead,
        double Rate, double Release, float Fade, float FadeRate, int NextShake, byte Flags, Color A, Color B, IList? Cuts);

    private Sample Decode(BinaryReader r, int tick)
    {
        int key = r.ReadInt32();
        string name = ReadName(r);
        int at = r.ReadInt32();
        uint random = r.ReadUInt32();
        int tier = r.ReadInt32(), target = r.ReadInt32();
        if (key == 0 || at < 0 || at > tick || tier is < 0 or > 10000 || target < -1) throw new InvalidDataException();
        var pos = ReadVector(r);
        var off = ReadVector(r);
        float rot = Number(r), size = Number(r, 0, 4096);
        var travel = new Vector3(Number(r), 0, Number(r));
        float seconds = Number(r, 0);
        var bend = new Vector3(Number(r), 0, Number(r));
        double elapsed = r.ReadDouble(), speed = r.ReadDouble(), end = r.ReadDouble();
        if (!(elapsed >= 0 && elapsed <= 1e8 && speed > 0 && speed <= 10000 &&
            ((end >= 0 && end <= 1e8) || double.IsPositiveInfinity(end)))) throw new InvalidDataException();
        float alpha = Number(r, 0, 1), fadeSpeed = Number(r, 0);
        int shakes = r.ReadInt32();
        byte flags = r.ReadByte();
        if (shakes < 0 || flags > 15) throw new InvalidDataException();
        bool tint = (flags & Tinted) != 0;
        Color a = tint ? ReadColor(r) : default, b = tint ? ReadColor(r) : default;
        int count = r.ReadByte();
        if (count > MaxCuts) throw new InvalidDataException();
        var list = count > 0 ? (IList)Activator.CreateInstance(cuts.FieldType)! : null;
        for (int i = 0; i < count; i++)
        {
            object c = Activator.CreateInstance(disc.DeclaringType!)!;
            disc.SetValue(c, r.ReadBoolean());
            x.SetValue(c, Number(r)); z.SetValue(c, Number(r));
            nx.SetValue(c, Number(r)); nz.SetValue(c, Number(r)); radius.SetValue(c, Number(r));
            list!.Add(c);
        }
        return new(key, name, at, random, tier, target, pos, off, rot, size, travel, seconds, bend,
            elapsed, speed, end, alpha, fadeSpeed, shakes, flags, a, b, list);
    }

    internal override MapVisualPlayback Create(Map map, MapComponent component) => new Player(this, map, component);

    private sealed class Player(ManaVisualAdapter api, Map map, MapComponent component) : MapVisualPlayback<Sample>
    {
        private readonly Dictionary<int, object> owned = new();
        private readonly HashSet<int> seen = new();

        protected override Sample Read(BinaryReader reader, int tick) => api.Decode(reader, tick);

        private readonly HashSet<object> created = new(ReferenceEqualityComparer.Instance);

        protected override bool Valid(Sample[] samples)
        {
            seen.Clear();
            foreach (var p in samples)
                if (!seen.Add(p.Id)) return false;
            return true;
        }

        protected override void Reconcile(Sample[] samples, int tick)
        {
            foreach (var (key, instance) in owned)
            {
                if (seen.Contains(key)) continue;
                api.dead.SetValue(instance, true);
                created.Remove(instance);
                owned.Remove(key);
            }
            if (samples.Length == 0) return;
            var list = api.Items(component);
            var available = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (object item in list)
                if (api.Active(item)) available.Add(item);
            foreach (var (key, instance) in owned)
            {
                if (available.Remove(instance)) continue;
                owned.Remove(key);
                created.Remove(instance);
            }

            int currentTick = ClientVisualTicker.ResolvePlaybackTick(tick);
            foreach (var p in samples)
            {
                bool fresh = !owned.TryGetValue(p.Id, out var item) || !api.Active(item) ||
                    (api.def.GetValue(item) as Def)?.defName != p.Name;
                if (fresh || (available.Count != 0 && created.Contains(item!)))
                {
                    var definition = fresh ? api.resolve(p.Name) : api.def.GetValue(item) as Def;
                    if (definition == null) continue;
                    // SpawnSetup can already have created a wall, zone or spirit.
                    // Adopt at most one matching local picture per host instance.
                    var local = available.FirstOrDefault(candidate => api.def.GetValue(candidate) == definition &&
                        ((Vector3)api.position.GetValue(candidate)! - p.Position).sqrMagnitude < 0.01f &&
                        ((api.anchor.GetValue(candidate) as Thing)?.thingIDNumber ?? -1) == p.Anchor);
                    // The spawn queue may trail the VFX stream. Transfer ownership
                    // to the later entity's native handle instead of drawing twice.
                    if (fresh || local != null)
                    {
                        if (item != null)
                        {
                            created.Remove(item);
                            api.dead.SetValue(item, true);
                        }
                        item = local;
                        fresh = true;
                    }
                    if (local != null) available.Remove(local);
                    if (item == null)
                    {
                        int before = list.Count;
                        api.add.Invoke(component, [definition, p.Position, p.Angle, p.Scale, p.Travel, p.Duration,
                            p.Seed, p.Level, p.Bend]);
                        if (list.Count != before + 1) continue;
                        item = list[before]!;
                        created.Add(item);
                    }
                    owned[p.Id] = item;
                }
                var target = api.anchor.GetValue(item) as Thing;
                if (!IsAnchorValidOnMap(target, map, p.Anchor))
                    target = p.Anchor >= 0 ? EntityLookup.FindThingOnMap(map, p.Anchor) : null;
                api.Restore(item!, p, target, currentTick, fresh);
            }
        }

        internal override void Clear()
        {
            // The framework removes dead instances and ends their loop sounds.
            foreach (object item in owned.Values) api.dead.SetValue(item, true);
            owned.Clear();
            created.Clear();
        }
    }

    internal static bool IsAnchorValidOnMap(Thing? target, Map? map, int expectedId)
    {
        if (target == null || map == null || expectedId < 0 || target.thingIDNumber != expectedId)
            return false;
        if (target.Spawned && ReferenceEquals(target.Map, map))
            return true;
        return target.ParentHolder is RimWorld.PawnFlyer { Spawned: true } flyer && ReferenceEquals(flyer.Map, map);
    }

    private void Restore(object item, Sample p, Thing? target, int tick, bool fresh)
    {
        double seconds = (tick - p.Start) * p.Rate / 60d + p.Lead;
        object s = state.GetValue(item)!;
        seed.SetValue(s, p.Seed);
        level.SetValue(s, p.Level);
        angle.SetValue(s, (double)p.Angle);
        scale.SetValue(s, (double)p.Scale);
        dx.SetValue(s, (double)p.Travel.x);
        dz.SetValue(s, (double)p.Travel.z);
        duration.SetValue(s, (double)p.Duration);
        bendX.SetValue(s, (double)p.Bend.x);
        bendZ.SetValue(s, (double)p.Bend.z);
        release.SetValue(s, p.Release);
        age.SetValue(s, seconds);
        state.SetValue(item, s);
        position.SetValue(item, p.Position);
        start.SetValue(item, p.Start);
        lead.SetValue(item, p.Lead);
        rate.SetValue(item, p.Rate);
        anchor.SetValue(item, target);
        offset.SetValue(item, p.Offset);
        fade.SetValue(item, p.Fade);
        fadeRate.SetValue(item, p.FadeRate);
        standing.SetValue(item, (p.Flags & Standing) != 0);
        silent.SetValue(item, (p.Flags & Silent) != 0);
        tinted.SetValue(item, (p.Flags & Tinted) != 0);
        tintA.SetValue(item, p.A);
        tintB.SetValue(item, p.B);
        cuts.SetValue(item, p.Cuts);
        // The generic sound channel already carries one-shots. Leave loop
        // sustainers to the visual player and preserve its local flash throttle.
        nextSound.SetValue(item, int.MaxValue);
        if ((p.Flags & Quiet) != 0) quiet.SetValue(item, true);
        if (fresh && seconds > .25) nextShake.SetValue(item, p.NextShake);
    }
}
