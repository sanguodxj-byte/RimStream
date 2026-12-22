using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop.Sync;

// Short, non-attached cosmetic effects use the existing lossy event batch.
// Never replay arbitrary FleckDefs or duplicate the explosion flash channel.
internal static class MapParticles
{
    internal static bool Supports(string? name) => name is
        "LightningGlow" or "DustPuff" or "DustPuffThick" or "Smoke" or "PsycastAreaEffect" or
        "PsycastSkipFlashEntry" or "PsycastSkipInnerExit" or "PsycastSkipOuterRingExit";

    private static uint Pack(Color color)
    {
        Color32 c = color;
        return (uint)(c.r | c.g << 8 | c.b << 16 | c.a << 24);
    }

    private static Color Unpack(uint c) => new Color32((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));

    internal static VisualEventEntry Capture(FleckCreationData f) =>
        new(VisualEventKind.Particle, f.def.defName, f.spawnPosition.x, f.spawnPosition.z, f.scale, 0)
        {
            Style = new(f.instanceColor is Color c ? Pack(c) : null, f.rotation, f.rotationRate, f.velocityAngle, f.velocitySpeed)
        };

    internal static VisualEventEntry? Capture(MoteText text)
    {
        if (string.IsNullOrEmpty(text.text) || Encoding.UTF8.GetByteCount(text.text) > SyncWireCodec.MaxMessageTextBytes)
            return null;
        return new VisualEventEntry(VisualEventKind.FloatingText, text.text, text.exactPosition.x, text.exactPosition.z,
            text.overrideTimeBeforeStartFadeout, 0) { Style = new(Pack(text.textColor)) };
    }

    internal static bool Valid(VisualEventEntry e) =>
        float.IsFinite(e.PosX) && float.IsFinite(e.PosZ) && e.Scale is >= -1 and <= 4096 &&
        Math.Abs(e.Style.Rotation) <= 100000 && Math.Abs(e.Style.Spin) <= 100000 &&
        Math.Abs(e.Style.Angle) <= 100000 && Math.Abs(e.Style.Speed) <= 10000;

    internal static void Replay(Map map, VisualEventEntry e)
    {
        var pos = new Vector3(e.PosX, 0f, e.PosZ);
        if (!pos.ToIntVec3().InBounds(map)) return;
        Color? tint = e.Style.Color is uint c ? Unpack(c) : null;
        if (e.Kind == VisualEventKind.FloatingText)
        {
            MoteMaker.ThrowText(pos, map, e.DefOrText, tint ?? Color.white, e.Scale);
            return;
        }
        if (!Supports(e.DefOrText) || DefDatabase<FleckDef>.GetNamedSilentFail(e.DefOrText) is not { } def) return;
        var data = FleckMaker.GetDataStatic(pos, map, def, e.Scale);
        data.instanceColor = tint;
        data.rotation = e.Style.Rotation;
        data.rotationRate = e.Style.Spin;
        data.velocityAngle = e.Style.Angle;
        data.velocitySpeed = e.Style.Speed;
        map.flecks.CreateFleck(data);
    }
}
